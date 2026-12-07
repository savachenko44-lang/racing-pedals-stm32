#pragma once

#include <stddef.h>
#include <stdint.h>

namespace PedalStorage {
constexpr unsigned PointCount = 9;
constexpr unsigned PageSize = 0x400;
constexpr int32_t MinSpan = 1000;
constexpr int32_t MaxSpan = 10000000;
constexpr int32_t RawLimit = 8000000;
constexpr uint16_t AxisMax = 65535;
constexpr uint16_t MaxDeadzone = 30;
constexpr uint16_t UserCurve = 4;

// E9.3 (FW-03): техническая допустимость диапазона (НЕ физическая достижимость
// максимума). Вычисления в int64_t, чтобы zero+span не переполнял int32_t.
inline bool rangeValid(int32_t zero, int32_t span) {
  if (span < MinSpan || span > MaxSpan) return false;
  if (zero <= -RawLimit || zero >= RawLimit) return false;
  const int64_t top = static_cast<int64_t>(zero) + span;
  if (top <= -RawLimit || top >= RawLimit) return false;
  return true;
}

struct PedalConfig {
  int32_t span;
  int32_t zero;
  bool zeroKnown;
  bool maxKnown;  // E14.2 MX: сохранённая калибровка максимума этой педали
  uint16_t deadzone;
  uint16_t curve;
  uint16_t points[PointCount];
};

struct Config {
  PedalConfig pedals[2];
};

inline Config defaults() {
  Config config = {{ {1500000, 0, false, false, 0, 0, {}}, {450000, 0, false, false, 0, 0, {}} }};
  for (auto &pedal : config.pedals)
    for (unsigned i = 0; i < PointCount; ++i)
      pedal.points[i] = (i * AxisMax + (PointCount - 1) / 2) / (PointCount - 1);
  return config;
}

constexpr uint16_t Magic = 0xA55B;
constexpr uint16_t Complete = 0x5AA5;
// E9.2: явная версия структуры записи. Несовместимая версия отвергается.
constexpr uint16_t StorageVersion = 3;
constexpr unsigned VersionIndex = 1;
constexpr unsigned GenerationIndex = 2;
constexpr unsigned CrcIndex = 34;
constexpr unsigned CommitIndex = 35;
constexpr unsigned RecordWords = 36;
constexpr unsigned RecordBytes = RecordWords * sizeof(uint16_t);
constexpr unsigned SlotsPerPage = PageSize / RecordBytes;

// Результат загрузки: чётко различает пустую Flash, корректную запись,
// повреждённые и несовместимые записи (FW-04).
enum LoadReason : uint8_t {
  LoadEmpty = 0,
  LoadLoaded = 1,
  LoadCorrupted = 2,
  LoadIncompatible = 3
};

// E9.2 (H4): база для не-калибровочных записей — сохранённый снимок, а не
// эффективная конфигурация с RAM-автонолем. Если сохранённой конфигурации
// нет, база — defaults() с zeroKnown=false (временный ноль не фиксируется).
inline Config persistBase(const Config &saved, bool savedOk) {
  return savedOk ? saved : defaults();
}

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
  words[VersionIndex] = StorageVersion;
  words[GenerationIndex] = generation;
  words[11] = 0;
  for (unsigned i = 0; i < 2; ++i) {
    const PedalConfig &pedal = config.pedals[i];
    split(words + 3 + 2 * i, pedal.span);
    split(words + 7 + 2 * i, pedal.zero);
    if (pedal.zeroKnown) words[11] |= 1u << i;
    if (pedal.maxKnown) words[11] |= 1u << (i + 2);
    words[12 + i] = pedal.deadzone;
    words[14 + i] = pedal.curve;
    for (unsigned j = 0; j < PointCount; ++j)
      words[16 + PointCount * i + j] = pedal.points[j];
  }
  words[CrcIndex] = checksum(words);
  words[CommitIndex] = Complete;
}

inline bool decode(const uint16_t *words, Config &config) {
  if (words[CommitIndex] != Complete || words[0] != Magic ||
      words[VersionIndex] != StorageVersion ||
      words[CrcIndex] != checksum(words) || (words[11] & ~0x000Fu) != 0) return false;
  Config candidate;
  for (unsigned i = 0; i < 2; ++i) {
    PedalConfig &pedal = candidate.pedals[i];
    pedal.span = signedValue(words[3 + 2 * i], words[4 + 2 * i]);
    pedal.zero = signedValue(words[7 + 2 * i], words[8 + 2 * i]);
    pedal.zeroKnown = words[11] & (1u << i);
    pedal.maxKnown = words[11] & (1u << (i + 2));
    pedal.deadzone = words[12 + i];
    pedal.curve = words[14 + i];
    if (pedal.span < MinSpan || pedal.span > MaxSpan ||
        pedal.zero <= -RawLimit || pedal.zero >= RawLimit ||
        pedal.deadzone > MaxDeadzone || pedal.curve > UserCurve) return false;
    if (!rangeValid(pedal.zero, pedal.span)) return false;  // E14.2 §2.2 п.2: строгая пара
    for (unsigned j = 0; j < PointCount; ++j) {
      pedal.points[j] = words[16 + PointCount * i + j];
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
 public:
  // E14.2 (§2.5): классифицированный исход записи.
  enum SaveOutcome : uint8_t {
    SaveVerified = 0,     // новая запись (или уже сохранённый payload) доказана read-back
    SaveVerifiedOld = 1,  // доказано прежнее состояние: запись не состоялась
    SaveUnknown = 2       // ни новый, ни прежний слот достоверно не доказаны (flash=1 у прошивки)
  };

 private:
  Flash &flash;
  int activePage = -1;
  uint16_t generation = 0;
  uint16_t lastWords[RecordWords] = {};

  struct Scan {
    bool have = false;
    int page = -1;
    int slot = -1;
    uint16_t generation = 0;
    uint16_t words[RecordWords] = {};
    // R2: равные поколения с различным payload, пара на расстоянии 32768 или
    // отсутствие строгого serial-максимума — однозначного победителя нет.
    bool collision = false;
    bool sawMagic = false;
    bool sawComplete = false;
    bool sawVersionOk = false;
    bool sawVersionBad = false;
    // H2 (reaudit): полное множество валидных кандидатов прохода — сравнение
    // двух проходов по победителю не замечает исчезновения/изменения нижнего
    // слота. Хранится (gen,page,slot) каждого кандидата; точное побайтовое
    // равенство payload обеспечивает снимок слов предыдущего прохода
    // (Journal::snapWords), с которым текущий проход сравнивается на лету.
    static const unsigned MaxCandidates = 2 * SlotsPerPage;
    unsigned candCount = 0;
    uint16_t candGeneration[MaxCandidates] = {};
    int8_t candPage[MaxCandidates] = {};
    int8_t candSlot[MaxCandidates] = {};
  };

  // H2 (final audit): снимок слов кандидатов предыдущего прохода (один буфер
  // на экземпляр Journal, переиспользуется каждым сканом). Точное сравнение
  // проходов — без 16-битного хеша: текущий кандидат сравнивается со снимком
  // ДО перезаписи его слота снимка, поэтому второй полный буфер не нужен.
  uint16_t snapWords[Scan::MaxCandidates][RecordWords];

  // Спорная (неразрешённая) операция для §2.5: ожидаемый payload и прежний снимок.
  bool pendingActive = false;
  uint16_t pendingWords[RecordWords] = {};
  uint16_t pendingGeneration = 0;
  int pendingPage = -1;
  int pendingSlot = -1;
  bool pendingHadPrevious = false;
  uint16_t pendingPrevWords[RecordWords] = {};
  int pendingPrevPage = -1;
  int pendingPrevSlot = -1;
  uint16_t pendingPrevGeneration = 0;
  uint16_t lastProvenWords[RecordWords] = {};  // R2: слова доказанного состояния после resolvePending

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

  // Одно независимое сканирование журнала. R2: сначала собираются только
  // (gen,page,slot) всех валидных кандидатов; победитель определяется строгим
  // serial-максимумом:
  //  - равный gen + идентичные words = дубликат одной записи (не коллизия);
  //  - равный gen + различные words = коллизия;
  //  - любая пара на расстоянии ровно 32768 = неоднозначность;
  //  - нет кандидата, строго новее каждого другого (1..32767) = неоднозначность.
  // prevForCompare != nullptr: проход сравнивается со снимком предыдущего
  // прохода точно (побайтово); расхождение фиксируется collision на этом проходе.
  Scan scanOnce(const Scan *prevForCompare = nullptr) {
    Scan best;
    struct GenRef { uint16_t generation; int page; int slot; };
    GenRef refs[2 * SlotsPerPage];
    unsigned refCount = 0;
    for (unsigned page = 0; page < 2; ++page) {
      for (unsigned slot = 0; slot < SlotsPerPage; ++slot) {
        const unsigned offset = slot * RecordBytes;
        if (flash.read(page, offset) != Magic) { continue; }
        best.sawMagic = true;
        if (flash.read(page, offset + 2 * CommitIndex) != Complete) continue;
        best.sawComplete = true;
        uint16_t words[RecordWords];
        readSlot(page, slot, words);
        if (words[VersionIndex] != StorageVersion) { best.sawVersionBad = true; continue; }
        best.sawVersionOk = true;
        Config candidate;
        if (!decode(words, candidate)) continue;
        if (refCount < 2 * SlotsPerPage) {
          refs[refCount].generation = words[GenerationIndex];
          refs[refCount].page = static_cast<int>(page);
          refs[refCount].slot = static_cast<int>(slot);
          // H2 (final): точное сравнение захваченных слов со снимком
          // предыдущего прохода до перезаписи снимка текущими словами.
          if (prevForCompare != nullptr && refCount < prevForCompare->candCount &&
              prevForCompare->candGeneration[refCount] == words[GenerationIndex] &&
              prevForCompare->candPage[refCount] == static_cast<int8_t>(page) &&
              prevForCompare->candSlot[refCount] == static_cast<int8_t>(slot) &&
              !wordsEqual(words, snapWords[refCount]))
            best.collision = true;
          for (unsigned w = 0; w < RecordWords; ++w) snapWords[refCount][w] = words[w];
          ++refCount;
          best.candGeneration[best.candCount] = words[GenerationIndex];
          best.candPage[best.candCount] = static_cast<int8_t>(page);
          best.candSlot[best.candCount] = static_cast<int8_t>(slot);
          ++best.candCount;
        }
      }
    }
    if (refCount == 0) return best;
    // Пара на расстоянии ровно 32768 не имеет однозначного порядка.
    // H2: конфликтующие payload одинакового поколения обнаруживаются среди
    // ВСЕХ валидных записей, а не только среди записей победителя.
    for (unsigned i = 0; i < refCount; ++i) {
      for (unsigned j = i + 1; j < refCount; ++j) {
        const uint16_t diff = static_cast<uint16_t>(refs[i].generation - refs[j].generation);
        if (diff == 0x8000) best.collision = true;
        if (refs[i].generation == refs[j].generation &&
            !wordsEqual(snapWords[i], snapWords[j]))
          best.collision = true;
      }
    }
    // Кандидаты строгого serial-максимума: против каждого другого age ∈ {0} ∪ [1,32767].
    int winnerIndex = -1;
    bool haveWinnerGen = false;
    uint16_t winnerGen = 0;
    for (unsigned i = 0; i < refCount; ++i) {
      bool strictMax = true;
      for (unsigned j = 0; j < refCount; ++j) {
        if (j == i) continue;
        const uint16_t age = static_cast<uint16_t>(refs[i].generation - refs[j].generation);
        if (age != 0 && age >= 0x8000) { strictMax = false; break; }
      }
      if (strictMax) {
        if (!haveWinnerGen) { haveWinnerGen = true; winnerGen = refs[i].generation; winnerIndex = (int)i; }
        else if (refs[i].generation != winnerGen) { best.collision = true; }
      }
    }
    if (!haveWinnerGen) {
      best.collision = true;
      return best;
    }
    // Все записи максимального поколения обязаны быть идентичны захваченным
    // словам снимка (без перечитываний: принятые слова = валидированные).
    for (unsigned i = 0; i < refCount; ++i) {
      if (refs[i].generation != winnerGen) continue;
      if (!wordsEqual(snapWords[i], snapWords[winnerIndex])) best.collision = true;
    }
    if (best.collision) return best;
    // H2 (final): перечитывание победителя обязано совпасть с захваченными
    // словами; расхождение — проход недостоверен (collision), а не defaults.
    {
      uint16_t reread[RecordWords];
      readSlot(refs[winnerIndex].page, refs[winnerIndex].slot, reread);
      if (!wordsEqual(reread, snapWords[winnerIndex])) {
        best.collision = true;
        return best;
      }
    }
    best.have = true;
    best.page = refs[winnerIndex].page;
    best.slot = refs[winnerIndex].slot;
    best.generation = winnerGen;
    for (unsigned i = 0; i < RecordWords; ++i) best.words[i] = snapWords[winnerIndex][i];
    return best;
  }

  static bool wordsEqual(const uint16_t *a, const uint16_t *b) {
    for (unsigned i = 0; i < RecordWords; ++i)
      if (a[i] != b[i]) return false;
    return true;
  }

  static bool sameScan(const Scan &a, const Scan &b) {
    if (a.have != b.have || a.collision != b.collision) return false;
    if (a.sawMagic != b.sawMagic || a.sawComplete != b.sawComplete ||
        a.sawVersionOk != b.sawVersionOk || a.sawVersionBad != b.sawVersionBad)
      return false;
    // H2: сравнивается полное множество кандидатов обоих проходов (метаданные
    // точно; payload — точное сравнение снимков в scanOnce, расхождение
    // помечается collision на сравниваемом проходе).
    if (a.candCount != b.candCount) return false;
    for (unsigned i = 0; i < a.candCount; ++i) {
      if (a.candGeneration[i] != b.candGeneration[i] || a.candPage[i] != b.candPage[i] ||
          a.candSlot[i] != b.candSlot[i])
        return false;
    }
    if (!a.have) return true;
    return a.page == b.page && a.slot == b.slot &&
           a.generation == b.generation && wordsEqual(a.words, b.words);
  }

  void adoptScan(const Scan &scan) {
    activePage = scan.page;
    generation = scan.generation;
    for (unsigned i = 0; i < RecordWords; ++i) lastWords[i] = scan.words[i];
  }

  // E14.2 (§2.5): два независимых прохода + двойное чтение спорного слота.
  // Возвращает true, если исход достоверно разрешён (isNew — новая или
  // прежняя запись доказана); provenGeneration — поколение доказанной записи
  // (0 при отсутствии записи). При true кэш журнала уже выставлен на
  // доказанное состояние; при false кэш не меняется.
  bool classifyState(const uint16_t *expectedWords, uint16_t expectedGeneration,
                     int expectedPage, int expectedSlot,
                     bool hadPrevious, const uint16_t *prevWords,
                     int prevPage, int prevSlot, uint16_t prevGeneration,
                     bool &isNew, uint16_t &provenGeneration,
                     uint16_t *provenWordsOut = nullptr) {
    const Scan a = scanOnce();
    const Scan b = scanOnce(&a);
    if (!sameScan(a, b)) return false;
    if (a.collision || b.collision) return false;  // R2: коллизия никогда не разрешается молча
    bool disputedValid = false;
    bool disputedIsExpected = false;
    if (expectedSlot >= 0 && expectedPage >= 0) {
      uint16_t d1[RecordWords], d2[RecordWords];
      readSlot(expectedPage, expectedSlot, d1);
      readSlot(expectedPage, expectedSlot, d2);
      if (!wordsEqual(d1, d2)) return false;
      Config decoded;
      disputedValid = decode(d1, decoded);
      disputedIsExpected = disputedValid && wordsEqual(d1, expectedWords);
    }
    if (a.have && a.page == expectedPage && a.slot == expectedSlot &&
        a.generation == expectedGeneration && wordsEqual(a.words, expectedWords) &&
        disputedIsExpected) {
      isNew = true;
      provenGeneration = expectedGeneration;
      if (provenWordsOut)
        for (unsigned i = 0; i < RecordWords; ++i) provenWordsOut[i] = a.words[i];
      adoptScan(a);
      return true;
    }
    // Любая валидная запись в спорном слоте, не являющаяся доказанной новой, —
    // неопределённость, а не доказанный отказ (R2/H2).
    if (disputedValid) return false;
    // Доказанное прежнее состояние: те же слова+gen (слот дубликата неважен).
    if (hadPrevious && a.have && a.generation == prevGeneration &&
        wordsEqual(a.words, prevWords)) {
      isNew = false;
      provenGeneration = prevGeneration;
      if (provenWordsOut)
        for (unsigned i = 0; i < RecordWords; ++i) provenWordsOut[i] = a.words[i];
      adoptScan(a);
      return true;
    }
    if (!hadPrevious && !a.have) {
      isNew = false;
      provenGeneration = 0;
      if (provenWordsOut)
        for (unsigned i = 0; i < RecordWords; ++i) provenWordsOut[i] = 0xFFFF;
      activePage = -1;
      generation = 0;
      return true;
    }
    return false;
  }

  SaveOutcome finishClassify(const uint16_t *expectedWords, uint16_t expectedGeneration,
                             int expectedPage, int expectedSlot,
                             bool hadPrevious, const uint16_t *prevWords,
                             int prevPage, int prevSlot, uint16_t prevGeneration,
                             uint16_t &provenGeneration) {
    bool isNew = false;
    if (classifyState(expectedWords, expectedGeneration, expectedPage, expectedSlot,
                      hadPrevious, prevWords, prevPage, prevSlot, prevGeneration,
                      isNew, provenGeneration)) {
      return isNew ? SaveVerified : SaveVerifiedOld;
    }
    // Неразрешимо: сохранить спорную операцию для LOAD/resolvePending (§2.5).
    pendingActive = true;
    for (unsigned i = 0; i < RecordWords; ++i) pendingWords[i] = expectedWords[i];
    pendingGeneration = expectedGeneration;
    pendingPage = expectedPage;
    pendingSlot = expectedSlot;
    pendingHadPrevious = hadPrevious;
    for (unsigned i = 0; i < RecordWords; ++i) pendingPrevWords[i] = prevWords[i];
    pendingPrevPage = prevPage;
    pendingPrevSlot = prevSlot;
    pendingPrevGeneration = prevGeneration;
    provenGeneration = generation;
    return SaveUnknown;
  }

  // E9.2 (I6, H2): определяет новейшую committed-запись по ФАКТИЧЕСКОМУ
  // содержимому Flash и обновляет только кэш журнала (activePage/generation/
  // lastWords). НЕ изменяет конфигурацию педалей в RAM и не сбрасывает
  // разделение saved/effective.
  void syncFromFlash() {
    const Scan scan = scanOnce();
    if (scan.collision) return;  // R2: неоднозначный журнал кэш не двигает
    if (!scan.have) {
      activePage = -1;
      generation = 0;
      return;
    }
    adoptScan(scan);
  }

public:
  explicit Journal(Flash &storage) : flash(storage) {}

  LoadReason load(Config &config) {
    config = defaults();
    activePage = -1;
    generation = 0;
    const Scan scan = scanOnce();
    if (scan.collision) return LoadCorrupted;  // R2: победителя нет — запись не выбирается
    if (scan.have) {
      Config candidate;
      if (decode(scan.words, candidate)) config = candidate;
      adoptScan(scan);
      return LoadLoaded;
    }
    if (!scan.sawMagic) return LoadEmpty;
    if (scan.sawComplete && scan.sawVersionBad && !scan.sawVersionOk) return LoadIncompatible;
    return LoadCorrupted;
  }

  // E14.2 (§2.5, reboot): два независимых сканирования. ambiguous=true, если
  // проходы выбрали разное достоверное состояние (тогда config — defaults и
  // вызывающий обязан держать flash=1 до достоверного LOAD).
  LoadReason loadVerified(Config &config, bool &ambiguous) {
    const Scan a = scanOnce();
    const Scan b = scanOnce(&a);
    ambiguous = !sameScan(a, b) || a.collision || b.collision;
    config = defaults();
    activePage = -1;
    generation = 0;
    if (ambiguous) return LoadCorrupted;
    if (a.have) {
      Config candidate;
      if (decode(a.words, candidate)) config = candidate;
      adoptScan(a);
      return LoadLoaded;
    }
    if (!a.sawMagic) return LoadEmpty;
    if (a.sawComplete && a.sawVersionBad && !a.sawVersionOk) return LoadIncompatible;
    return LoadCorrupted;
  }

  uint16_t generationValue() const { return generation; }
  int activePageValue() const { return activePage; }
  bool hasRecord() const { return activePage >= 0; }
  bool hasPendingUnknown() const { return pendingActive; }

  // E14.2 (§2.5): разрешить ранее сохранённую спорную операцию повторными
  // чтениями без записи. true — исход доказан (isNew), кэш выставлен на
  // доказанное состояние; false — по-прежнему неопределённо.
  bool resolvePending(bool &isNew, uint16_t &provenGeneration) {
    uint16_t provenWords[RecordWords];
    return resolvePending(isNew, provenGeneration, provenWords);
  }

  bool resolvePending(bool &isNew, uint16_t &provenGeneration, uint16_t *provenWordsOut) {
    if (!pendingActive) return false;
    if (!classifyState(pendingWords, pendingGeneration, pendingPage, pendingSlot,
                       pendingHadPrevious, pendingPrevWords, pendingPrevPage,
                       pendingPrevSlot, pendingPrevGeneration,
                       isNew, provenGeneration, provenWordsOut)) {
      return false;
    }
    if (provenWordsOut)
      for (unsigned i = 0; i < RecordWords; ++i) lastProvenWords[i] = provenWordsOut[i];
    pendingActive = false;
    return true;
  }

  const uint16_t *lastProvenWordsData() const { return lastProvenWords; }

  // E14.2 (§2.5): ожидаемые данные спорной операции для вызывающего (при proven new).
  const uint16_t *pendingWordsData() const { return pendingWords; }
  uint16_t pendingGenerationValue() const { return pendingGeneration; }

  // E14.2 (§2.2 п.4, §2.5): запись с классификацией исхода. При любой ошибке
  // erase/program/read-back исход определяется повторными чтениями, а не
  // одним API-возвратом: provenGeneration — поколение доказанной записи
  // (при SaveUnknown — прежнее подтверждённое поколение кэша).
  SaveOutcome saveClassified(const Config &config, uint16_t &provenGeneration) {
    provenGeneration = generation;
    if (pendingActive) return SaveUnknown;
    // H2 (reaudit+final): при недоказанном состоянии журнала запись запрещена —
    // ни одного программирования до двух согласованных полных сканов без
    // коллизии. Основа записи выводится ТОЛЬКО из доказанной пары сканов:
    // подтверждающий третий скан обязан с ней совпасть (никаких одиночных
    // перечитываний после пары, меняющих основу). Последняя подтверждённая
    // конфигурация не уничтожается.
    const Scan preA = scanOnce();
    const Scan preB = scanOnce(&preA);
    if (!sameScan(preA, preB) || preA.collision) {
      provenGeneration = generation;
      return SaveUnknown;
    }
    {
      const Scan confirm = scanOnce(&preB);
      if (!sameScan(preA, confirm) || confirm.collision) {
        provenGeneration = generation;
        return SaveUnknown;
      }
    }
    if (preA.have) adoptScan(preA);
    else { activePage = -1; generation = 0; }

    const bool hadPrevious = preA.have;
    const int prevPage = preA.page;
    const int prevSlot = preA.slot;
    const uint16_t prevGeneration = preA.generation;
    uint16_t prevWords[RecordWords];
    for (unsigned i = 0; i < RecordWords; ++i) prevWords[i] = preA.words[i];

    uint16_t words[RecordWords];
    encode(config, static_cast<uint16_t>(generation + 1), words);
    Config checked;
    if (!decode(words, checked)) {
      provenGeneration = generation;
      return SaveVerifiedOld;  // валидация до записи: Flash не трогали, прежнее состояние доказано кэшем
    }
    // E9.2 (H1): идентичная конфигурация — сравнение payload
    // [GenerationIndex+1 .. CrcIndex), т.е. слова 3–33 включительно.
    if (activePage >= 0) {
      unsigned i = GenerationIndex + 1;
      while (i < CrcIndex && words[i] == lastWords[i]) ++i;
      if (i == CrcIndex) {
        provenGeneration = generation;
        return SaveVerified;
      }
    }

    const uint16_t newGeneration = words[GenerationIndex];
    // H2: горизонт serial-сравнения — если среди существующих валидных записей
    // есть поколение ровно на 32768 старше нового, запись создаст неоднозначную
    // пару и reboot станет ambiguous. Запись блокируется до программирования;
    // прежняя подтверждённая запись сохраняется как однозначный победитель.
    {
      for (unsigned i = 0; i < preA.candCount; ++i) {
        if (static_cast<uint16_t>(newGeneration - preA.candGeneration[i]) == 0x8000) {
          provenGeneration = generation;
          return SaveUnknown;
        }
      }
    }
    // Никогда не стираем страницу с последней корректной записью.
    const unsigned page = activePage >= 0 ? 1 - activePage : 0;
    int slot = emptySlot(page);
    if (slot < 0) {
      if (!flash.erase(page)) {
        return finishClassify(words, newGeneration, static_cast<int>(page), -1,
                              hadPrevious, prevWords, prevPage, prevSlot, prevGeneration,
                              provenGeneration);
      }
      slot = 0;
    }
    const unsigned offset = slot * RecordBytes;
    bool failed = false;
    for (unsigned i = 0; i < CommitIndex && !failed; ++i) {
      if (words[i] != 0xFFFF && !flash.program(page, offset + 2 * i, words[i])) failed = true;
      else if (flash.read(page, offset + 2 * i) != words[i]) failed = true;
    }
    const unsigned commit = offset + 2 * CommitIndex;
    if (!failed && (!flash.program(page, commit, Complete) ||
                    flash.read(page, commit) != Complete)) {
      failed = true;
    }
    if (!failed) {
      // E9.2 (H3): обязательная полная верификация перечитанного слота.
      uint16_t written[RecordWords];
      readSlot(page, slot, written);
      if (written[0] != Magic || written[VersionIndex] != StorageVersion ||
          written[CommitIndex] != Complete || written[CrcIndex] != checksum(written) ||
          written[GenerationIndex] != words[GenerationIndex]) {
        failed = true;
      } else {
        Config decoded;
        if (!decode(written, decoded)) {
          failed = true;
        } else {
          uint16_t expect[RecordWords], actual[RecordWords];
          encode(config, 0, expect);
          encode(decoded, 0, actual);
          for (unsigned i = 0; i < RecordWords; ++i)
            if (i != GenerationIndex && expect[i] != actual[i]) failed = true;
        }
      }
    }
    if (failed) {
      return finishClassify(words, newGeneration, static_cast<int>(page), slot,
                            hadPrevious, prevWords, prevPage, prevSlot, prevGeneration,
                            provenGeneration);
    }

    // H2: успешное программирование слота само по себе не доказывает, что новый
    // экземпляр Journal однозначно выберет эту запись при reboot. SaveVerified
    // возвращается только классификатором по двум полным сканам.
    return finishClassify(words, newGeneration, static_cast<int>(page), slot,
                          hadPrevious, prevWords, prevPage, prevSlot, prevGeneration,
                          provenGeneration);
  }

  bool save(const Config &config) {
    uint16_t provenGeneration = 0;
    // Совместимость существующих тестовых стендов: булевый исход = «доказано
    // новое/уже сохранённое состояние». Неопределённый исход — false, но
    // состояние pending при этом сохранено внутри журнала для §2.5.
    return saveClassified(config, provenGeneration) == SaveVerified;
  }
};
}