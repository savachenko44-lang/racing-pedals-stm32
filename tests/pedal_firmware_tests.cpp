#include "../pedal_curve.h"

#include <assert.h>
#include <initializer_list>
#include <stdio.h>

using namespace PedalStorage;

struct FlashModel {
  uint16_t page[2][PageSize / 2];
  int operations = 0;
  int interruptAt = -1;
  bool torn = false;

  FlashModel() {
    for (auto &words : page)
      for (auto &word : words) word = 0xFFFF;
  }

  uint16_t read(unsigned index, unsigned offset) const {
    assert(index < 2 && offset < PageSize && offset % 2 == 0);
    return page[index][offset / 2];
  }

  bool program(unsigned index, unsigned offset, uint16_t word) {
    assert(read(index, offset) == 0xFFFF);
    uint16_t &target = page[index][offset / 2];
    if (operations++ == interruptAt) {
      if (torn) target = word | 0x0100;
      return false;
    }
    target = word;
    return true;
  }

  bool erase(unsigned index) {
    if (operations++ == interruptAt) {
      if (torn)
        for (unsigned i = 0; i < PageSize / 4; ++i) page[index][i] = 0xFFFF;
      return false;
    }
    for (auto &word : page[index]) word = 0xFFFF;
    return true;
  }

  void legacy(unsigned index, unsigned key, uint16_t value) {
    page[index][2 + 2 * key] = value;
    page[index][3 + 2 * key] = key;
  }
};

static void checkConfig(const Config &actual, const Config &expected) {
  uint16_t left[RecordWords], right[RecordWords];
  encode(actual, 0, left);
  encode(expected, 0, right);
  for (unsigned i = 0; i < RecordWords; ++i) assert(left[i] == right[i]);
}

static void testCurve() {
  PedalConfig pedal = defaults().pedals[0];
  assert(pedal.points[5] == 639 && pedal.points[8] == 1023);
  pedal.span = 10000;
  pedal.zero = -500;
  pedal.deadzone = 20;
  pedal.curve = UserCurve;
  pedal.points[0] = 128;
  pedal.points[1] = 240;
  pedal.points[8] = 900;
  assert(pedalAxis(pedal, -600) == 128);
  assert(pedalAxis(pedal, -500) == 128);
  assert(pedalAxis(pedal, 1500) == 128);
  assert(pedalAxis(pedal, 2000) == 184);
  assert(pedalAxis(pedal, 2500) == 240);
  assert(pedalAxis(pedal, 9500) == 900);
  assert(pedalAxis(pedal, 10500) == 900);
  pedal.deadzone = 0;
  pedal.points[0] = 1;
  assert(pedalAxis(pedal, -500) == 1);
  for (pedal.curve = 0; pedal.curve < UserCurve; ++pedal.curve)
    assert(pedalAxis(pedal, -500) == 0 && pedalAxis(pedal, 9500) == 1023);
  assert(sampleFresh(249, 100) && !sampleFresh(250, 100));
  assert(sampleFresh(48, UINT32_MAX - 100) && !sampleFresh(49, UINT32_MAX - 100));
}

static void testLegacy() {
  FlashModel flash;
  flash.page[1][0] = 0;
  flash.legacy(1, 0, 0xA55A);
  flash.legacy(1, 1, 12345);
  flash.legacy(1, 2, 0);
  flash.legacy(1, 5, 45);
  flash.legacy(1, 7, 4);
  flash.legacy(1, 9, 0xFFFE);
  flash.legacy(1, 10, 0xFFFF);
  flash.legacy(1, 13, 999);

  Config expected = defaults();
  expected.pedals[0].span = 12345;
  expected.pedals[0].zero = -2;
  expected.pedals[0].zeroKnown = true;
  expected.pedals[0].deadzone = 30;
  for (int cut = 0; cut < (int)RecordWords; ++cut) {
    FlashModel trial = flash;
    Journal<FlashModel> writer(trial);
    Config config;
    assert(writer.load(config));
    checkConfig(config, expected);
    trial.interruptAt = cut;
    writer.save(config);
    assert(trial.read(1, 0) == 0 && trial.read(1, 4) == 0xA55A);
    Journal<FlashModel> reboot(trial);
    reboot.load(config);
    checkConfig(config, expected);
  }
}

static void testInterruptedSave(bool rollover) {
  FlashModel original;
  Journal<FlashModel> journal(original);
  Config previous;
  assert(!journal.load(previous));
  const unsigned saves = rollover ? 2 * SlotsPerPage : 2;
  for (unsigned i = 0; i < saves; ++i) {
    previous.pedals[0].points[0] = i + 1;
    assert(journal.save(previous));
  }
  const int unchangedOperations = original.operations;
  assert(journal.save(previous) && original.operations == unchangedOperations);
  Config next = previous;
  next.pedals[0].points[0] += 100;
  next.pedals[1].points[8] -= 200;

  FlashModel successful = original;
  Journal<FlashModel> successWriter(successful);
  Config loaded;
  successWriter.load(loaded);
  assert(successWriter.save(next));
  const int writeOperations = successful.operations - original.operations;
  assert(writeOperations == (int)RecordWords + (rollover ? 1 : 0));

  for (int cut = 0; cut < writeOperations; ++cut) {
    for (bool torn : {false, true}) {
      FlashModel trial = original;
      trial.interruptAt = trial.operations + cut;
      trial.torn = torn;
      Journal<FlashModel> interrupted(trial);
      interrupted.load(loaded);
      assert(!interrupted.save(next));
      Journal<FlashModel> reboot(trial);
      reboot.load(loaded);
      checkConfig(loaded, previous);
      assert(reboot.save(next));
      Journal<FlashModel> retry(trial);
      retry.load(loaded);
      checkConfig(loaded, next);
    }
  }
}

static void testGenerationAndCrc() {
  FlashModel flash;
  Config old = defaults(), next = old, loaded;
  next.pedals[1].points[0] = 500;
  encode(old, 0xFFFF, flash.page[0]);
  encode(next, 0, flash.page[1]);
  Journal<FlashModel> reboot(flash);
  reboot.load(loaded);
  checkConfig(loaded, next);
  flash.page[1][24] ^= 1;
  reboot.load(loaded);
  checkConfig(loaded, old);
}

int main() {
  testCurve();
  testLegacy();
  testInterruptedSave(false);
  testInterruptedSave(true);
  testGenerationAndCrc();
  puts("Firmware curve, sensor timeout and two-page journal tests passed.");
}
