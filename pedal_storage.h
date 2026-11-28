#pragma once

#include <stddef.h>
#include <stdint.h>

namespace PedalStorage {
constexpr unsigned PointCount = 9;
constexpr unsigned PageSize = 0x400;
constexpr int32_t MinSpan = 1000;
constexpr int32_t MaxSpan = 10000000;
constexpr int32_t RawLimit = 8000000;
constexpr uint16_t AxisMax = 1023;
constexpr uint16_t MaxDeadzone = 30;
constexpr uint16_t UserCurve = 4;

struct PedalConfig {
  int32_t span;
  int32_t zero;
  bool zeroKnown;
  uint16_t deadzone;
  uint16_t curve;
  uint16_t points[PointCount];
};

struct Config {
  PedalConfig pedals[2];
};

inline Config defaults() {
  Config config = {{ {1500000, 0, false, 0, 0, {}}, {450000, 0, false, 0, 0, {}} }};
  for (auto &pedal : config.pedals)
    for (unsigned i = 0; i < PointCount; ++i)
      pedal.points[i] = (i * AxisMax + (PointCount - 1) / 2) / (PointCount - 1);
  return config;
}

constexpr uint16_t Magic = 0xA55B;
constexpr uint16_t Complete = 0x5AA5;
constexpr unsigned CrcIndex = 33;
constexpr unsigned CommitIndex = 34;
constexpr unsigned RecordWords = 35;
constexpr unsigned RecordBytes = RecordWords * sizeof(uint16_t);
constexpr unsigned SlotsPerPage = PageSize / RecordBytes;

inline uint16_t checksum(const uint16_t *words) {
  uint16_t crc = 0xFFFF;
  for (unsigned i = 0; i < CrcIndex; ++i) {
    crc ^= words[i];
    for (unsigned bit = 0; bit < 16; ++bit)
      crc = (crc & 0x8000) ? (crc << 1) ^ 0x1021 : crc << 1;
  }
  return crc;
}

inline int32_t signedValue(uint16_t low, uint16_t high) {
  return static_cast<int32_t>((static_cast<uint32_t>(high) << 16) | low);
}

inline void split(uint16_t *words, int32_t value) {
  const uint32_t bits = static_cast<uint32_t>(value);
  words[0] = bits & 0xFFFF;
  words[1] = bits >> 16;
}

inline void encode(const Config &config, uint16_t generation, uint16_t *words) {
  words[0] = Magic;
  words[1] = generation;
  words[10] = 0;
  for (unsigned i = 0; i < 2; ++i) {
    const PedalConfig &pedal = config.pedals[i];
    split(words + 2 + 2 * i, pedal.span);
    split(words + 6 + 2 * i, pedal.zero);
    if (pedal.zeroKnown) words[10] |= 1u << i;
    words[11 + i] = pedal.deadzone;
    words[13 + i] = pedal.curve;
    for (unsigned j = 0; j < PointCount; ++j)
      words[15 + PointCount * i + j] = pedal.points[j];
  }
  words[CrcIndex] = checksum(words);
  words[CommitIndex] = Complete;
}

inline bool decode(const uint16_t *words, Config &config) {
  if (words[CommitIndex] != Complete || words[0] != Magic ||
      words[CrcIndex] != checksum(words) || words[10] > 3) return false;
  Config candidate;
  for (unsigned i = 0; i < 2; ++i) {
    PedalConfig &pedal = candidate.pedals[i];
    pedal.span = signedValue(words[2 + 2 * i], words[3 + 2 * i]);
    pedal.zero = signedValue(words[6 + 2 * i], words[7 + 2 * i]);
    pedal.zeroKnown = words[10] & (1u << i);
    pedal.deadzone = words[11 + i];
    pedal.curve = words[13 + i];
    if (pedal.span < MinSpan || pedal.span > MaxSpan ||
        pedal.zero <= -RawLimit || pedal.zero >= RawLimit ||
        pedal.deadzone > MaxDeadzone || pedal.curve > UserCurve) return false;
    for (unsigned j = 0; j < PointCount; ++j) {
      pedal.points[j] = words[15 + PointCount * i + j];
      if (pedal.points[j] > AxisMax) return false;
    }
  }
  config = candidate;
  return true;
}

// Flash exposes two independently erasable pages and 16-bit programming.
// Alternate pages so the last commit and the candidate never share an
// erase unit. Append within each page to amortize erases.
template<class Flash>
class Journal {
  Flash &flash;
  int activePage = -1;
  int legacyPage = -1;
  uint16_t generation = 0;
  uint16_t lastWords[RecordWords] = {};

  void readSlot(unsigned page, unsigned slot, uint16_t *words) const {
    for (unsigned i = 0; i < RecordWords; ++i)
      words[i] = flash.read(page, slot * RecordBytes + 2 * i);
  }

  int emptySlot(unsigned page) const {
    for (unsigned slot = 0; slot < SlotsPerPage; ++slot) {
      uint16_t words[RecordWords];
      readSlot(page, slot, words);
      unsigned i = 0;
      while (i < RecordWords && words[i] == 0xFFFF) ++i;
      if (i == RecordWords) return slot;
    }
    return -1;
  }

  bool legacyWord(unsigned page, unsigned key, uint16_t &value) const {
    for (unsigned offset = PageSize - 2; offset >= 6; offset -= 4) {
      if (flash.read(page, offset) != key) continue;
      value = flash.read(page, offset - 2);
      return true;
    }
    return false;
  }

  bool loadLegacy(Config &config) {
    // The old emulator used 0x0000 for a valid page and 0xEEEE for a
    // receiving page. Prefer the valid page if a transfer was interrupted.
    const uint16_t states[] = {0x0000, 0xEEEE};
    for (uint16_t state : states) {
      for (unsigned page = 0; page < 2; ++page) {
        uint16_t magic;
        if (flash.read(page, 0) != state ||
            !legacyWord(page, 0, magic) || magic != 0xA55A) continue;
        legacyPage = page;
        for (unsigned i = 0; i < 2; ++i) {
          PedalConfig &pedal = config.pedals[i];
          uint16_t low, high, zone;
          if (legacyWord(page, 1 + 2 * i, low) && legacyWord(page, 2 + 2 * i, high)) {
            const int32_t span = signedValue(low, high);
            if (span >= MinSpan && span <= MaxSpan) pedal.span = span;
          }
          if (legacyWord(page, 9 + 2 * i, low) && legacyWord(page, 10 + 2 * i, high)) {
            const int32_t zero = signedValue(low, high);
            if (zero > -RawLimit && zero < RawLimit) {
              pedal.zero = zero;
              pedal.zeroKnown = true;
            }
          }
          if (legacyWord(page, 5 + i, zone) && zone <= 50)
            pedal.deadzone = zone > MaxDeadzone ? MaxDeadzone : zone;
        }
        return true;
      }
    }
    return false;
  }

public:
  explicit Journal(Flash &storage) : flash(storage) {}

  bool load(Config &config) {
    config = defaults();
    activePage = legacyPage = -1;
    generation = 0;
    for (unsigned page = 0; page < 2; ++page) {
      for (unsigned slot = 0; slot < SlotsPerPage; ++slot) {
        const unsigned offset = slot * RecordBytes;
        if (flash.read(page, offset) != Magic ||
            flash.read(page, offset + 2 * CommitIndex) != Complete) continue;
        uint16_t words[RecordWords];
        readSlot(page, slot, words);
        const uint16_t age = words[1] - generation;
        if (activePage >= 0 && (age == 0 || age >= 0x8000)) continue;
        Config candidate;
        if (!decode(words, candidate)) continue;
        config = candidate;
        activePage = page;
        generation = words[1];
        for (unsigned i = 0; i < RecordWords; ++i) lastWords[i] = words[i];
      }
    }
    if (activePage >= 0) return false;
    return loadLegacy(config);
  }

  bool save(const Config &config) {
    uint16_t words[RecordWords];
    encode(config, generation + 1, words);
    Config checked;
    if (!decode(words, checked)) return false;
    if (activePage >= 0) {
      unsigned i = 2;
      while (i < CrcIndex && words[i] == lastWords[i]) ++i;
      if (i == CrcIndex) return true;
    }

    const unsigned page = activePage >= 0 ? 1 - activePage : (legacyPage == 0 ? 1 : 0);
    int slot = emptySlot(page);
    // Never append into the old emulator's log, even if a portion is blank.
    if (flash.read(page, 0) == 0 || flash.read(page, 0) == 0xEEEE)
      slot = -1;
    if (slot < 0) {
      if (!flash.erase(page)) return false;
      slot = 0;
    }
    const unsigned offset = slot * RecordBytes;
    for (unsigned i = 0; i < CommitIndex; ++i) {
      if (words[i] != 0xFFFF && !flash.program(page, offset + 2 * i, words[i])) return false;
      if (flash.read(page, offset + 2 * i) != words[i]) return false;
    }
    const unsigned commit = offset + 2 * CommitIndex;
    if (!flash.program(page, commit, Complete) || flash.read(page, commit) != Complete)
      return false;
    activePage = page;
    generation = words[1];
    for (unsigned i = 0; i < RecordWords; ++i) lastWords[i] = words[i];
    return true;
  }
};
}
