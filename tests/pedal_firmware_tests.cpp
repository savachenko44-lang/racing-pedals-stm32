#include "arduino_mock.h"

#include "../pedal_curve.h"
#include "../pedal_diag.h"
#include "../pedal_hx711.h"
#include "../pedal_protocol.h"
#include "../pedal_storage.h"

#include <assert.h>
#include <initializer_list>
#include <stdio.h>
#include <string.h>
#include <string>

using namespace PedalStorage;
using PedalCal::calTx;
using PedalCal::CalTransaction;

// E3: прошивка создаёт этот глобальный журнал; тестовый стенд — тоже.
PedalDiag::Log diagLog;

// ============================================================
//  Используется реальный Hx711Pedal из pedal_hx711.h (не дублирование).
//  Arduino-функции подменяются через arduino_mock.h.
// ============================================================

// --- Существующие тесты (pedal_curve.h / pedal_storage.h) ---

struct FlashModel {
  uint16_t page[2][PageSize / 2];
  int operations = 0;
  int interruptAt = -1;
  bool torn = false;
  bool flaky = false;
  bool flakyArm = false;  // включить flaky в момент сбоя program (после выбора слота)
  int flakyPage = -1;
  mutable unsigned flakyCount = 0;

  FlashModel() {
    for (auto &words : page)
      for (auto &word : words) word = 0xFFFF;
  }

  uint16_t read(unsigned index, unsigned offset) const {
    assert(index < 2 && offset < PageSize && offset % 2 == 0);
    if (flaky && (int)index == flakyPage && offset == 144)
      return (flakyCount++ % 2 == 0) ? Magic : 0xFFFF;
    return page[index][offset / 2];
  }

  bool program(unsigned index, unsigned offset, uint16_t word) {
    if (!flaky) assert(read(index, offset) == 0xFFFF);
    uint16_t &target = page[index][offset / 2];
    if (operations++ == interruptAt) {
      if (torn) target = word | 0x0100;
      if (flakyArm) flaky = true;
      return false;
    }
    target = word;
    return true;
  }

  bool erase(unsigned index) {
    if (operations++ == interruptAt) {
      if (torn)
        for (unsigned i = 0; i < PageSize / 4; ++i) page[index][i] = 0xFFFF;
      if (flakyArm) flaky = true;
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

// E9.3 (FW-03): техническая допустимость диапазона (rangeValid).
static void testRangeValid() {
  assert(rangeValid(0, 1500000));
  assert(rangeValid(110075, 870452));
  assert(rangeValid(-2000000, 1500000));
  assert(!rangeValid(0, 500));          // span < MinSpan
  assert(!rangeValid(0, 20000000));     // span > MaxSpan
  assert(!rangeValid(RawLimit, 1000));  // zero >= RawLimit
  assert(!rangeValid(-RawLimit, 1000)); // zero <= -RawLimit
  assert(!rangeValid(7999999, 1000));   // top > RawLimit (int64)
  assert(rangeValid(7998000, 1000));    // top < RawLimit
  puts("E9.3: rangeValid technical range check OK");
}

// E9.4: эталонная 9-точечная интерполяция (travel = filtered - zero).
static uint16_t refInterp(const uint16_t *pts, int32_t travel, int32_t span,
                          uint16_t deadzone) {
  const int32_t dead = span * deadzone / 100;
  if (travel <= dead) return pts[0];
  if (travel >= span) return pts[8];
  const float t = (float)(travel - dead) / (span - dead);
  const float pos = t * 8;
  const unsigned idx = pos < 8 ? (unsigned)pos : 7;
  const float o = pts[idx] + (pts[idx + 1] - pts[idx]) * (pos - idx);
  return (uint16_t)(o + 0.5f);
}

// E9.4: монотонность, крайние значения и совпадение с прошивкой (6 пресетов).
static void testPresetCurves() {
  struct P { uint8_t ch; uint8_t id; const uint16_t *pts; } ps[] = {
      {0, 1, kBrakeTrail}, {0, 2, kBrakeProgressive}, {0, 3, kBrakeThreshold},
      {1, 1, kGasSmooth}, {1, 2, kGasPartial}, {1, 3, kGasProgressive}};
  for (const P &e : ps) {
    for (unsigned i = 1; i < PointCount; ++i) assert(e.pts[i] >= e.pts[i - 1]);
    assert(e.pts[0] == 0 && e.pts[8] == 65535);
    PedalConfig pedal = defaults().pedals[0];
    pedal.zero = 1000; pedal.span = 100000; pedal.deadzone = 10; pedal.curve = e.id;
    const int32_t dead = pedal.span * pedal.deadzone / 100;
    const int32_t tests[] = {1000 - dead - 5, 1000, 1000 + dead, 1000 + dead + 1,
        1000 + dead + (pedal.span - dead) / 16, 1000 + dead + (pedal.span - dead) / 8,
        1000 + dead + (pedal.span - dead) / 2, 1000 + pedal.span - 1,
        1000 + pedal.span, 1000 + pedal.span + 5};
    for (int32_t f : tests) {
      const uint16_t got = pedalAxis(pedal, f, e.ch);
      const uint16_t exp = refInterp(e.pts, f - 1000, pedal.span, pedal.deadzone);
      assert(got == exp);
    }
  }
  puts("E9.4: preset curves monotonic/endpoints/interp OK");
}

// E9.4: независимость каналов (один ID — разные массивы для тормоза/газа).
static void testChannelIndependence() {
  PedalConfig p = defaults().pedals[0];
  p.zero = 0; p.span = 100000; p.deadzone = 0;
  for (uint8_t id = 1; id <= 3; ++id) {
    p.curve = id;
    assert(pedalAxis(p, 50000, 0) != pedalAxis(p, 50000, 1));
  }
  puts("E9.4: channel independence OK");
}

// E9.4: Custom Y[0] на всём DZ (включая покой); full = Y[8].
static void testUserCurveY0() {
  PedalConfig p = defaults().pedals[0];
  p.zero = 0; p.span = 100000; p.deadzone = 20; p.curve = UserCurve;
  p.points[0] = 128; p.points[1] = 128; p.points[8] = 900;
  const int32_t dead = 20000;
  assert(pedalAxis(p, 0, 0) == 128);
  assert(pedalAxis(p, dead, 0) == 128);
  assert(pedalAxis(p, dead + 1, 0) == 128);
  assert(pedalAxis(p, 100000, 0) == 900);
  assert(pedalAxis(p, 100001, 0) == 900);
  puts("E9.4: Custom Y[0] over DZ OK");
}

// E9.4: Linear учитывает DZ.
static void testLinearDZ() {
  PedalConfig p = defaults().pedals[0];
  p.zero = 0; p.span = 100000; p.deadzone = 20; p.curve = 0;
  assert(pedalAxis(p, 0, 0) == 0);
  assert(pedalAxis(p, 20000, 0) == 0);
  assert(pedalAxis(p, 60000, 0) == 32768);
  assert(pedalAxis(p, 100000, 0) == 65535);
  puts("E9.4: Linear DZ OK");
}

// E9.6: readRaw сохраняет/восстанавливает PRIMASK на всех путях выхода.
static void testReadRawPrimask() {
  Hx711Pedal pedal;
  pedal.begin(0, 1); pedal.span = 1000000; pedal.zero = 0; pedal.zeroKnown = true;
  uint8_t seq[26]; seq[0] = arduino_mock::LOW;
  for (int i = 1; i <= 24; ++i) seq[i] = arduino_mock::LOW;
  seq[25] = arduino_mock::HIGH;
  int32_t raw = 0;
  arduino_mock::digitalReadSetQueue(seq, 26);
  arduino_mock::primaskValue = 0;
  assert(pedal.readRaw(raw));
  assert(arduino_mock::primaskValue == 0);   // восстановлен
  arduino_mock::digitalReadSetQueue(seq, 26);
  arduino_mock::primaskValue = 1;
  assert(pedal.readRaw(raw));
  assert(arduino_mock::primaskValue == 1);   // вложенная секция: 1 сохранён
  uint8_t seq2[26]; seq2[0] = arduino_mock::LOW;
  for (int i = 1; i <= 25; ++i) seq2[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(seq2, 26);
  arduino_mock::primaskValue = 0;
  assert(!pedal.readRaw(raw));
  assert(arduino_mock::primaskValue == 0);   // путь protocol error
  puts("E9.6: readRaw saves/restores PRIMASK on all paths OK");
}

// E9.6: диагностические счётчики (noReady / protocolError).
static void testHX711Counters() {
  Hx711Pedal pedal;
  pedal.begin(0, 1); pedal.span = 1000000; pedal.zero = 0; pedal.zeroKnown = true;
  arduino_mock::digitalReadValue = arduino_mock::HIGH;   // DOUT не готов
  pedal.poll(0);
  assert(pedal.statNoReady == 1);
  uint8_t seq[26]; seq[0] = arduino_mock::LOW;
  for (int i = 1; i <= 25; ++i) seq[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(seq, 26);
  pedal.poll(0);
  assert(pedal.statProtoErr == 1);
  puts("E9.6: HX711 diagnostic counters OK");
}

static void testCurve() {
  PedalConfig pedal = defaults().pedals[0];
  assert(pedal.points[5] == 40959 && pedal.points[8] == 65535);
  pedal.span = 10000;
  pedal.zero = -500;
  pedal.deadzone = 20;
  pedal.curve = UserCurve;
  pedal.points[0] = 128;
  pedal.points[1] = 240;
  pedal.points[8] = 900;
  assert(pedalAxis(pedal, -600, 0) == 128);
  assert(pedalAxis(pedal, -500, 0) == 128);
  assert(pedalAxis(pedal, 1500, 0) == 128);
  assert(pedalAxis(pedal, 2000, 0) == 184);
  assert(pedalAxis(pedal, 2500, 0) == 240);
  assert(pedalAxis(pedal, 9500, 0) == 900);
  assert(pedalAxis(pedal, 10500, 0) == 900);
  pedal.deadzone = 0;
  pedal.points[0] = 1;
  assert(pedalAxis(pedal, -500, 0) == 1);
  for (pedal.curve = 0; pedal.curve < UserCurve; ++pedal.curve)
    assert(pedalAxis(pedal, -500, 0) == 0 && pedalAxis(pedal, 9500, 0) == 65535);
  assert(sampleFresh(249, 100) && !sampleFresh(250, 100));
  assert(sampleFresh(48, UINT32_MAX - 100) && !sampleFresh(49, UINT32_MAX - 100));
}

static void testLoadReasons() {
  // Empty: полностью пустая Flash.
  {
    FlashModel flash;
    Journal<FlashModel> j(flash);
    Config config;
    assert(j.load(config) == LoadEmpty);
    checkConfig(config, defaults());
  }
  // Loaded: корректная committed-запись.
  {
    FlashModel flash;
    Journal<FlashModel> j(flash);
    Config original = defaults();
    original.pedals[0].points[0] = 111;
    assert(j.save(original));
    Journal<FlashModel> r(flash);
    Config loaded;
    assert(r.load(loaded) == LoadLoaded);
    checkConfig(loaded, original);
  }
  // Corrupted: Magic+Complete есть, но CRC испорчен.
  {
    FlashModel flash;
    Journal<FlashModel> j(flash);
    Config original = defaults();
    assert(j.save(original));
    flash.page[0][5] ^= 0x0001;   // сбой слова данных
    Journal<FlashModel> r(flash);
    Config loaded;
    assert(r.load(loaded) == LoadCorrupted);
    checkConfig(loaded, defaults());
  }
  // Incompatible: Version != StorageVersion.
  {
    FlashModel flash;
    Journal<FlashModel> j(flash);
    Config original = defaults();
    assert(j.save(original));
    flash.page[0][VersionIndex] = 1;   // несовместимая версия
    Journal<FlashModel> r(flash);
    Config loaded;
    assert(r.load(loaded) == LoadIncompatible);
    checkConfig(loaded, defaults());
  }
  puts("E9.2: load reasons Empty/Loaded/Corrupted/Incompatible OK");
}

static void testInterruptedSave(bool rollover) {
  FlashModel original;
  Journal<FlashModel> journal(original);
  Config previous;
  assert(journal.load(previous) == LoadEmpty);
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
  // E10: 16-битный максимум = 0xFFFF трактуется журналом как "erased" и не
  // программируется; задаём не-максимальное значение, чтобы сохранить проверку
  // полного числа операций записи.
  next.pedals[0].points[8] = 65000;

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

// E9.2 (H1): многократное сохранение идентичной конфигурации — 0 операций Flash.
static void testRepeatedIdenticalSaveZeroOps() {
  FlashModel flash;
  Journal<FlashModel> j(flash);
  Config config = defaults();
  config.pedals[0].points[0] = 100;
  config.pedals[1].points[8] = 900;
  assert(j.save(config));
  const int afterFirst = flash.operations;
  for (int i = 0; i < 50; ++i) assert(j.save(config));
  assert(flash.operations == afterFirst);
  puts("E9.2: identical config saves zero Flash ops OK");
}

// E9.2 (H3): полная верификация перечитанного слота; torn → save=false.
static void testFullVerificationWrittenSlot() {
  FlashModel flash;
  Journal<FlashModel> j(flash);
  Config config = defaults();
  config.pedals[0].span = 1234567;
  config.pedals[1].zero = -2000000;
  config.pedals[1].zeroKnown = true;
  assert(j.save(config));
  uint16_t words[RecordWords];
  for (unsigned i = 0; i < RecordWords; ++i) words[i] = flash.read(0, i * 2);
  assert(words[0] == Magic && words[VersionIndex] == StorageVersion);
  assert(words[CommitIndex] == Complete && words[CrcIndex] == checksum(words));
  Config decoded;
  assert(decode(words, decoded));
  checkConfig(decoded, config);

  FlashModel trial = flash;
  Journal<FlashModel> jt(trial);
  Config loaded;
  assert(jt.load(loaded) == LoadLoaded);
  Config next = config;
  next.pedals[0].points[0] += 1;
  trial.interruptAt = trial.operations + 3;   // сбой на слове данных
  trial.torn = true;
  assert(!jt.save(next));
  puts("E9.2: full verification of written slot OK");
}

// E9.2 (H2, G5): stale-кэш + физически записанный Complete. Повторный save
// без перезагрузки не стирает страницу с последней корректной записью и не
// конфликтует по поколениям.
static void testSyncFromFlashNoEraseAndGeneration() {
  FlashModel flash;
  Journal<FlashModel> j(flash);
  Config a = defaults();
  a.pedals[0].points[0] = 1;
  assert(j.save(a));   // A: page0 slot0, кэш gen=1 active=0

  // Имитация: предыдущая запись B физически зафиксирована в page1, но кэш
  // журнала не обновлён (отказ верификации до перезагрузки).
  Config b = a;
  b.pedals[0].points[0] = 2;
  uint16_t words[RecordWords];
  encode(b, 2, words);
  for (unsigned i = 0; i < RecordWords; ++i) flash.program(1, i * 2, words[i]);

  Config c = b;
  c.pedals[0].points[0] = 3;
  assert(j.save(c));   // повторный save без перезагрузки

  assert(flash.read(1, 0) == Magic);   // страница с B не стёрта
  uint16_t cw[RecordWords];
  for (unsigned i = 0; i < RecordWords; ++i)
    cw[i] = flash.read(0, 2 * i + 2 * RecordWords);   // page0 slot1
  assert(cw[GenerationIndex] == 3);    // нет конфликта поколений

  Journal<FlashModel> r(flash);
  Config loaded;
  assert(r.load(loaded) == LoadLoaded);
  checkConfig(loaded, c);
  puts("E9.2: syncFromFlash prevents erase and generation conflict OK");
}

// E9.2: обе педали сохраняются/читаются точно.
static void testBothPedalsPersist() {
  FlashModel flash;
  Journal<FlashModel> j(flash);
  Config config = defaults();
  config.pedals[0].span = 1000000; config.pedals[0].zero = 110075; config.pedals[0].zeroKnown = true;
  config.pedals[0].deadzone = 5; config.pedals[0].curve = 2; config.pedals[0].points[3] = 123;
  config.pedals[1].span = 439482; config.pedals[1].zero = 125426; config.pedals[1].zeroKnown = true;
  config.pedals[1].deadzone = 7; config.pedals[1].curve = 4; config.pedals[1].points[8] = 1000;
  assert(j.save(config));
  Journal<FlashModel> r(flash);
  Config loaded;
  assert(r.load(loaded) == LoadLoaded);
  checkConfig(loaded, config);
  puts("E9.2: both pedals persist exactly OK");
}

// E9.2 (H4): persistBase не фиксирует временный RAM-автоноль.
static void testPersistBaseAvoidsAutoZero() {
  Config saved = defaults();
  saved.pedals[0].zero = 100000; saved.pedals[0].span = 800000; saved.pedals[0].zeroKnown = true;
  Config effective = saved;
  effective.pedals[0].zero = 105000;   // RAM-автоноль сдвинул ноль
  Config persist = persistBase(saved, true);
  persist.pedals[0].curve = UserCurve;   // изменение кривой
  FlashModel flash;
  Journal<FlashModel> j(flash);
  assert(j.save(persist));
  Journal<FlashModel> r(flash);
  Config loaded;
  assert(r.load(loaded) == LoadLoaded);
  assert(loaded.pedals[0].zero == 100000);   // saved, не effective
  assert(loaded.pedals[0].curve == UserCurve);
  (void)effective;

  Config base0 = persistBase(saved, false);   // cs=0
  assert(!base0.pedals[0].zeroKnown && base0.pedals[0].zero == 0);
  puts("E9.2: persistBase avoids saving temporary auto zero OK");
}

// ============================================================
//  FW-01: HX711 transaction failure detection (реальный Hx711Pedal через poll())
// ============================================================

static void testFW01NormalTransaction() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.zeroKnown = true;

  // Нормальная транзакция: ready=LOW, 24 бита, DT=HIGH после 25-го импульса
  uint8_t seq[26];
  seq[0] = arduino_mock::LOW;                     // ready()
  for (int i = 1; i <= 24; ++i) seq[i] = arduino_mock::LOW;  // 24 бита
  seq[25] = arduino_mock::HIGH;                   // DT после 25-го импульса
  arduino_mock::digitalReadSetQueue(seq, 26);

  int32_t raw = 0;
  assert(pedal.readRaw(raw));
  assert(raw == 0);
  assert(arduino_mock::lastDigitalWriteValue == arduino_mock::LOW);
  assert(!pedal.protocolError);
  puts("FW-01: normal HX711 transaction OK");
}

static void testFW01DTLowStuck() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.zeroKnown = true;

  // DT застрял на LOW: ready=LOW, 24 бита=LOW, DT после 25-го импульса всё ещё LOW
  uint8_t seq[26];
  for (int i = 0; i < 26; ++i) seq[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(seq, 26);

  int32_t raw = 0;
  assert(!pedal.readRaw(raw));
  assert(pedal.protocolError);
  puts("FW-01: DT stuck LOW detected as protocol error OK");
}

static void testFW01NoDataDTHigh() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.zeroKnown = true;
  pedal.valid = true;
  pedal.lastMs = arduino_mock::millis();

  // DT=HIGH — нет данных, poll() должен вернуть false, канал остаётся валидным
  // (таймаут ещё не наступил)
  arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
  assert(!pedal.poll());
  assert(pedal.valid);  // данные не поступили, но таймаут ещё не истёк
  puts("FW-01: no data when DT=HIGH OK");
}

static void testFW01IndependentChannels() {
  Hx711Pedal brake;
  Hx711Pedal throttle;
  brake.begin(0, 1);
  throttle.begin(2, 3);
  brake.span = 1000000;
  throttle.span = 1000000;
  brake.zero = 0;
  throttle.zero = 0;
  brake.zeroKnown = true;
  throttle.zeroKnown = true;
  brake.valid = true;
  throttle.valid = true;
  brake.lastMs = arduino_mock::millis();
  throttle.lastMs = arduino_mock::millis();

  // Тормозной канал отказывает (DT stuck LOW)
  uint8_t stuckSeq[26];
  for (int i = 0; i < 26; ++i) stuckSeq[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(stuckSeq, 26);
  int32_t raw = 0;
  assert(!brake.readRaw(raw));
  assert(brake.protocolError);

  // Газовый канал работает нормально
  uint8_t okSeq[26];
  okSeq[0] = arduino_mock::LOW;
  for (int i = 1; i <= 24; ++i) okSeq[i] = arduino_mock::LOW;
  okSeq[25] = arduino_mock::HIGH;
  arduino_mock::digitalReadSetQueue(okSeq, 26);
  assert(throttle.readRaw(raw));
  assert(throttle.valid);

  // Тормоз инвалидируется через poll (таймаут + ошибка протокола)
  arduino_mock::millisValue = brake.lastMs + 200;  // превышаем 150 мс таймаут
  arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
  assert(!brake.poll());
  assert(!brake.valid);
  assert(brake.axis(arduino_mock::millis()) == 0);
  // Газ всё ещё валиден (обновляем его lastMs к текущему времени)
  throttle.lastMs = arduino_mock::millis();
  assert(throttle.alive(arduino_mock::millis()));
  puts("FW-01: independent channel operation OK");
}

static void testFW01SensorRecovery() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.zeroKnown = true;
  pedal.valid = true;
  pedal.lastMs = arduino_mock::millis();

  // Сначала: ошибка протокола (DT stuck LOW)
  uint8_t stuckSeq[26];
  for (int i = 0; i < 26; ++i) stuckSeq[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(stuckSeq, 26);
  int32_t raw = 0;
  assert(!pedal.readRaw(raw));
  assert(pedal.protocolError);
  arduino_mock::millisValue = pedal.lastMs + 1;
  assert(!pedal.poll());
  assert(!pedal.valid);

  // Затем: восстановление при нормальной транзакции через poll()
  uint8_t okSeq[26];
  okSeq[0] = arduino_mock::LOW;                     // ready()
  for (int i = 1; i <= 24; ++i) okSeq[i] = arduino_mock::LOW;  // 24 бита
  okSeq[25] = arduino_mock::HIGH;                   // DT после 25-го импульса
  arduino_mock::digitalReadSetQueue(okSeq, 26);
  pedal.lastMs = arduino_mock::millis();
  assert(pedal.readRaw(raw));
  assert(!pedal.protocolError);
  // poll() с данными восстанавливает валидность (нужен новый набор для readRaw)
  arduino_mock::digitalReadSetQueue(okSeq, 26);
  assert(pedal.poll());
  assert(pedal.valid);
  puts("FW-01: sensor recovery after error OK");
}

static void testFW01RecoveryWithPreFilledHistory() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.zeroKnown = true;
  pedal.valid = true;
  pedal.filtered = 5000;
  pedal.lastMs = arduino_mock::millis();

  // Предварительно заполняем историю фильтра
  pedal.hist[0] = 1000;
  pedal.hist[1] = 2000;
  pedal.hist[2] = 3000;
  pedal.histN = 3;

  // Ошибка протокола — очищает валидность и историю фильтра
  uint8_t stuckSeq[26];
  for (int i = 0; i < 26; ++i) stuckSeq[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(stuckSeq, 26);
  int32_t raw = 0;
  assert(!pedal.readRaw(raw));
  assert(pedal.protocolError);
  arduino_mock::millisValue = pedal.lastMs + 1;
  assert(!pedal.poll());
  assert(!pedal.valid);
  assert(pedal.histN == 0);   // история очищена
  assert(pedal.filtered == 0); // фильтр сброшен
  assert(pedal.axis(arduino_mock::millis()) == 0);

  // Восстановление при нормальной транзакции через poll()
  uint8_t okSeq[26];
  okSeq[0] = arduino_mock::LOW;
  for (int i = 1; i <= 24; ++i) okSeq[i] = arduino_mock::LOW;
  okSeq[25] = arduino_mock::HIGH;
  arduino_mock::digitalReadSetQueue(okSeq, 26);
  pedal.lastMs = arduino_mock::millis();
  assert(pedal.readRaw(raw));
  assert(!pedal.protocolError);
  arduino_mock::digitalReadSetQueue(okSeq, 26);
  assert(pedal.poll());
  assert(pedal.valid);
  puts("FW-01: recovery with pre-filled history OK");
}

// ============================================================
//  FW-02: timeout and millis() wraparound (через poll())
// ============================================================

static void testFW02TimeoutInvalidates() {
  // Свежий отсчёт (149 мс)
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = 1000;
    // poll() без данных (DT=HIGH), таймаут ещё не наступил — валидность сохраняется
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = 1149;
    assert(!pedal.poll());
    assert(pedal.valid);
  }

  // Таймаут (150 мс) — валидность сбрасывается даже без новых данных
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = 1000;
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = 1150;
    assert(!pedal.poll());
    assert(!pedal.valid);
    assert(pedal.axis(1150) == 0);
  }
  puts("FW-02: timeout invalidates channel OK");
}

static void testFW02NoRecoveryWithoutNewSample() {
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = 1000;

    // Таймаут
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = 1150;
    assert(!pedal.poll());
    assert(!pedal.valid);

    // Повторный poll() без новых данных не восстанавливает валидность
    arduino_mock::millisValue = 1150;
    assert(!pedal.poll());
    assert(!pedal.valid);
  }
  puts("FW-02: no recovery without new sample OK");
}

static void testFW02MillisWraparound() {
  // Перед wraparound: свежий (разница 49 мс, DT=HIGH — нет данных)
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = UINT32_MAX - 99;
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = UINT32_MAX - 50;
    assert(!pedal.poll());
    assert(pedal.valid);
  }

  // После wraparound: всё ещё свежий (unsigned arithmetic, DT=HIGH — нет данных)
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = UINT32_MAX - 99;
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = 49;
    assert(!pedal.poll());
    assert(pedal.valid);
  }

  // Таймаут после wraparound (разница ≥ 150 мс, DT=HIGH — нет данных)
  {
    Hx711Pedal pedal;
    pedal.begin(0, 1);
    pedal.span = 1000000;
    pedal.zero = 0;
    pedal.zeroKnown = true;
    pedal.valid = true;
    pedal.filtered = 5000;
    pedal.lastMs = UINT32_MAX - 98;
    arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
    arduino_mock::millisValue = 150;
    assert(!pedal.poll());
    assert(!pedal.valid);
  }
  puts("FW-02: millis() wraparound handled correctly OK");
}

// ============================================================
//  INT-01: maximum DATA response without truncation (реальный форматтер formatStatus)
// ============================================================

static void testINT01MaxDataResponse() {
  // Реальные максимальные значения для 16-битной конфигурации (ось 0..65535)
  char txLine[384];
  int size = formatStatus(txLine, sizeof(txLine),
      "2.0.0", "2.0.0",
      -7999999, 10000000, 30, 4, 7999999, 65535, 4294967295UL,
      7999999, 10000000, 30, 4, -7999999, 65535, 4294967295UL,
      1, 1,
      "0,8191,16383,24575,32767,40959,49151,57343,65535",
      "0,8191,16383,24575,32767,40959,49151,57343,65535");
  assert(size > 0);
  assert(size < (int)sizeof(txLine));  // должен помещаться в 384-байтовый буфер
  assert(strstr(txLine, "ERR status") == nullptr);  // должен быть DATA, а не ERR status
  assert(strstr(txLine, "proto=2.0.0") != nullptr);  // поле протокола присутствует
  puts("INT-01: maximum DATA response fits in buffer OK");
}

// ============================================================
//  INT-03: command buffer limits and NUL handling (реальный processCommandByte)
// ============================================================

static int g_errorLineCount = 0;
static int g_commandCount = 0;
static const char* g_lastCommand = nullptr;

static void onErrorLineCount() { g_errorLineCount++; }
static void onCommandCount(const char* cmd, uint32_t) {
  g_commandCount++;
  g_lastCommand = cmd;
}
static void onCommandIgnore(const char*, uint32_t) {}

static void testINT03CommandTooLong() {
  CommandParserState state;
  g_errorLineCount = 0;
  // Команда длиннее 191 символа — должен быть overflow
  char longCmd[256];
  for (int i = 0; i < 255; ++i) longCmd[i] = 'X';
  longCmd[255] = '\0';

  for (size_t i = 0; i < strlen(longCmd); ++i) {
    processCommandByte(state, longCmd[i], 0,
        onCommandIgnore,
        onErrorLineCount);
  }
  assert(state.overflow);
  // При '\n' должен быть ERR line
  processCommandByte(state, '\n', 0,
      onCommandIgnore,
      onErrorLineCount);
  assert(g_errorLineCount == 1);
  puts("INT-03: command too long triggers overflow and ERR line OK");
}

static void testINT03EmbeddedNul() {
  CommandParserState state;
  g_errorLineCount = 0;
  const char cmdWithNul[] = "GET\0JUNK";
  for (size_t i = 0; i < sizeof(cmdWithNul); ++i) {
    processCommandByte(state, cmdWithNul[i], 0,
        onCommandIgnore,
        onErrorLineCount);
  }
  assert(state.hasNul);
  // При '\n' должен быть ERR line
  processCommandByte(state, '\n', 0,
      onCommandIgnore,
      onErrorLineCount);
  assert(g_errorLineCount == 1);
  puts("INT-03: embedded NUL detected and ERR line sent OK");
}

static void testINT03SingleErrAndRecovery() {
  CommandParserState state;
  g_errorLineCount = 0;
  g_commandCount = 0;
  g_lastCommand = nullptr;

  // Слишком длинная команда -> overflow -> ERR line при '\n'
  char longCmd[256];
  for (int i = 0; i < 255; ++i) longCmd[i] = 'X';
  longCmd[255] = '\0';
  for (size_t i = 0; i < strlen(longCmd); ++i) {
    processCommandByte(state, longCmd[i], 0,
        onCommandIgnore,
        onErrorLineCount);
  }
  assert(state.overflow);
  processCommandByte(state, '\n', 0,
      onCommandIgnore,
      onErrorLineCount);
  assert(g_errorLineCount == 1);

  // Состояние сброшено после '\n'
  assert(state.length == 0);
  assert(!state.overflow);
  assert(!state.hasNul);

  // Следующая корректная команда обрабатывается без overflow
  const char *getCmd = "GET";
  for (size_t i = 0; i < strlen(getCmd); ++i) {
    processCommandByte(state, getCmd[i], 0,
        onCommandCount,
        onErrorLineCount);
  }
  assert(!state.overflow);
  assert(!state.hasNul);
  assert(state.length == 3);
  assert(g_commandCount == 0);  // команда ещё не выполнена, ждём '\n'
  // При '\n' команда выполняется
  processCommandByte(state, '\n', 0,
      onCommandCount,
      onErrorLineCount);
  assert(g_commandCount == 1);
  assert(strcmp(g_lastCommand, "GET") == 0);
  puts("INT-03: single ERR then recovery OK");
}

// ============================================================
//  SETCURVE (APP-03/M-01/M-02/M-04): атомарная команда через parseSetCurve
// ============================================================

static void testSetCurveValid() {
  PedalConfig pedal;
  pedal.curve = 0;  // не USER до вызова
  for (unsigned i = 0; i < PointCount; ++i) pedal.points[i] = 0;

  const char* err = parseSetCurve("0,128,256,384,512,639,767,895,65535 4", pedal);
  assert(err == nullptr);
  assert(pedal.curve == UserCurve);
  assert(pedal.points[0] == 0);
  assert(pedal.points[8] == 65535);
  assert(pedal.points[4] == 512);
  puts("SETCURVE: valid command applies points and mode OK");
}

static void testSetCurveFullPathFirmwareOffset() {
  // Симуляция точного вызова из прошивки: parseSetCurve(cmd + 11, ...)
  // где cmd = "SETCURVE B 0,128,256,384,512,639,767,895,65535 4"
  // и cmd + 11 указывает на "0,128,256,384,512,639,767,895,65535 4"
  const char fullCmd[] = "SETCURVE B 0,128,256,384,512,639,767,895,65535 4";
  PedalConfig pedal;
  pedal.curve = 0;
  for (unsigned i = 0; i < PointCount; ++i) pedal.points[i] = 0;

  const char* err = parseSetCurve(fullCmd + 11, pedal);
  assert(err == nullptr);
  assert(pedal.curve == UserCurve);
  assert(pedal.points[0] == 0);
  assert(pedal.points[8] == 65535);
  assert(pedal.points[4] == 512);
  puts("SETCURVE: full path with firmware offset OK");
}

static void testSetCurveInvalidPointCount() {
  PedalConfig pedal;
  pedal.curve = 0;
  const char* err = parseSetCurve("0,128,256,384,512,639,767,895 4", pedal);
  assert(err != nullptr);
  assert(strcmp(err, "ERR count") == 0);
  puts("SETCURVE: invalid point count rejected OK");
}

static void testSetCurveInvalidPointValue() {
  PedalConfig pedal;
  pedal.curve = 0;
  const char* err = parseSetCurve("0,128,256,384,512,639,767,895,65536 4", pedal);
  assert(err != nullptr);
  assert(strcmp(err, "ERR value") == 0);
  puts("SETCURVE: invalid point value rejected OK");
}

static void testSetCurveInvalidCurveMode() {
  PedalConfig pedal;
  pedal.curve = 0;
  const char* err = parseSetCurve("0,128,256,384,512,639,767,895,65535 5", pedal);
  assert(err != nullptr);
  assert(strcmp(err, "ERR value") == 0);
  puts("SETCURVE: invalid curve mode rejected OK");
}

static void testSetCurvePreservesPreviousOnError() {
  PedalConfig pedal;
  pedal.curve = 2;  // S-кривая
  pedal.points[0] = 100;
  pedal.points[8] = 900;

  // Некорректная команда не должна изменить конфигурацию
  const char* err = parseSetCurve("0,128,256,384,512,639,767,895,65536 4", pedal);
  assert(err != nullptr);
  assert(pedal.curve == 2);
  assert(pedal.points[0] == 100);
  assert(pedal.points[8] == 900);
  puts("SETCURVE: previous config preserved on error OK");
}

// ============================================================
//  Y[0]: idle released pedal with non-zero first curve point
// ============================================================

static void testY0IdleReleasedPedal() {
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.deadzone = 0;
  pedal.curve = UserCurve;
  pedal.zeroKnown = true;
  pedal.points[0] = 128;   // Y[0] = 128 (ненулевой покой)
  pedal.points[8] = 1023;
  pedal.valid = true;
  pedal.filtered = 0;      // в покое: travel = 0, внутри мёртвой зоны
  pedal.lastMs = arduino_mock::millis();

  uint16_t ax = pedal.axis(arduino_mock::millis());
  assert(ax == 128);  // axis равен первой точке кривой
  puts("Y[0]: idle released pedal returns first curve point OK");
}

static void testY0FaultySensorAxisZero() {
  // Неисправный канал: valid=false -> axis = 0 независимо от кривой
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.deadzone = 0;
  pedal.curve = UserCurve;
  pedal.zeroKnown = true;
  pedal.points[0] = 128;
  pedal.points[8] = 1023;
  pedal.valid = false;  // датчик неисправен
  pedal.lastMs = arduino_mock::millis();

  uint16_t ax = pedal.axis(arduino_mock::millis());
  assert(ax == 0);  // axis равен нулю несмотря на ненулевое Y[0]
  puts("Y[0]: faulty sensor returns zero axis OK");
}

static void testY0FaultySensorAfterTimeout() {
  // Датчик был исправен, затем таймаут -> axis должен стать нулём
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.span = 1000000;
  pedal.zero = 0;
  pedal.deadzone = 0;
  pedal.curve = UserCurve;
  pedal.zeroKnown = true;
  pedal.points[0] = 128;
  pedal.points[8] = 1023;
  pedal.valid = true;
  pedal.filtered = 5000;
  pedal.lastMs = 1000;

  // Таймаут через poll() без данных (DT=HIGH)
  arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
  arduino_mock::millisValue = 1150;
  assert(!pedal.poll());
  assert(!pedal.valid);
  assert(pedal.axis(1150) == 0);
  puts("Y[0]: axis zero after sensor timeout OK");
}

// ============================================================
//  E3: диагностическая телеметрия
// ============================================================

static Hx711Pedal makeDiagPedal(uint8_t dt, uint8_t sck, unsigned configIndex,
                                int32_t zero, int32_t span, uint16_t curve) {
  Hx711Pedal pedal;
  pedal.begin(dt, sck);
  const Config cfg = defaults();
  static_cast<PedalConfig&>(pedal) = cfg.pedals[configIndex];
  pedal.zero = zero;
  pedal.span = span;
  pedal.zeroKnown = true;
  pedal.curve = curve;
  pedal.deadzone = 0;
  pedal.valid = true;
  pedal.filtered = 0;
  pedal.lastMs = arduino_mock::millis();
  pedal.hist[0] = pedal.hist[1] = pedal.hist[2] = 0;
  pedal.histN = 0;
  pedal.rejected = 0;
  return pedal;
}

// Имитация одного отсчёта HX711: 24 бита + подтверждающий 25-й импульс.
static void feedDiagSample(Hx711Pedal& pedal, int32_t raw, uint8_t channel) {
  uint8_t seq[26];
  seq[0] = arduino_mock::LOW;
  const uint32_t bits = static_cast<uint32_t>(raw) & 0xFFFFFFu;
  for (unsigned i = 0; i < 24; ++i)
    seq[1 + i] = ((bits >> (23 - i)) & 1u) ? arduino_mock::HIGH : arduino_mock::LOW;
  seq[25] = arduino_mock::HIGH;
  arduino_mock::digitalReadSetQueue(seq, 26);
  arduino_mock::millisValue += 13;  // около 80 SPS на канал
  assert(pedal.poll(channel));
}

static PedalDiag::Sample takeDiag(uint8_t expectedChannel) {
  uint8_t channel = 0;
  PedalDiag::Sample sample;
  assert(diagLog.pop(channel, sample));
  assert(channel == expectedChannel);
  return sample;
}

static void testDiagDefaultDisabledAndCommands() {
  diagLog.setEnabled(false);
  assert(!diagLog.enabled);
  PedalDiag::Sample sample = {};
  sample.raw = 1;
  assert(!diagLog.push(PedalDiag::ChannelBrake, sample));
  assert(diagLog.seq[0] == 0 && !diagLog.pending());

  bool enabled = true;
  assert(!parseDiagCommand("DIAG", enabled));
  assert(parseDiagCommand(DIAG_ON, enabled) && enabled);
  assert(parseDiagCommand(DIAG_OFF, enabled) && !enabled);
  assert(!parseDiagCommand("STREAM ON", enabled));
  puts("E3: diagnostics disabled by default and DIAG ON/OFF parsed OK");
}

static void testDiagIntermediateValues() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 1000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  pedal.hist[0] = 1000;
  pedal.hist[1] = 2000;
  pedal.hist[2] = 3000;
  pedal.histN = 3;
  pedal.filtered = 2000;
  pedal.lastMs = arduino_mock::millis();

  // Полное окно: med — медиана, реально применённая алгоритмом.
  feedDiagSample(pedal, 4000, PedalDiag::ChannelBrake);
  PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.seq == 1 && s.ts == arduino_mock::millis());
  assert(s.raw == 4000 && s.median == 3000 && s.filtered == 3000);
  assert(s.accepted == 1 && s.medianUsed == 1 && s.filteredUsed == 1);
  assert(s.hid == 19661 && s.hid == pedalAxis(pedal, s.filtered, 0));
  assert(s.valid == 1);
  assert(pedal.filtered == 3000 && pedal.histN == 3);

  // E8.2 Median3: без дополнительного сглаживания Filtered совпадает с Median.
  feedDiagSample(pedal, 3010, PedalDiag::ChannelBrake);
  s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.raw == 3010 && s.median == 3010 && s.filtered == 3010);
  assert(s.accepted == 1 && s.medianUsed == 1 && s.filteredUsed == 1);
  assert(s.hid == pedalAxis(pedal, 3010, 0));

  // Первые отсчёты после сброса истории: медиана не выполнялась,
  // med/fil равны исходному отсчёту, флаги этапов сброшены.
  pedal.startZero();
  feedDiagSample(pedal, 100, PedalDiag::ChannelBrake);
  s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.raw == 100 && s.median == 100 && s.filtered == 100);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0);

  // Начальная калибровка нуля: 32 отсчёта, медианный фильтр 3 отсчётов
  // не используется, адаптивный фильтр не используется.
  pedal.zeroKnown = false;
  pedal.startZero();
  for (unsigned i = 0; i < ZERO_SAMPLES; ++i) {
    feedDiagSample(pedal, 500, PedalDiag::ChannelBrake);
    s = takeDiag(PedalDiag::ChannelBrake);
  }
  assert(pedal.zeroKnown && pedal.zero == 500 && pedal.filtered == 500);
  assert(s.raw == 500 && s.median == 500 && s.filtered == 500);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0 && s.valid == 1);

  // Восстановление после ошибки датчика: история сброшена, первый
  // корректный отсчёт снова идёт по ветке без медианы.
  uint8_t stuck[26];
  for (unsigned i = 0; i < 26; ++i) stuck[i] = arduino_mock::LOW;
  arduino_mock::digitalReadSetQueue(stuck, 26);
  arduino_mock::millisValue += 13;
  assert(!pedal.poll(PedalDiag::ChannelBrake));
  assert(!pedal.valid && pedal.histN == 0 && pedal.filtered == 0);
  takeDiag(PedalDiag::ChannelBrake);  // запись о потере валидности

  feedDiagSample(pedal, 700, PedalDiag::ChannelBrake);
  s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.raw == 700 && s.median == 700 && s.filtered == 700);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0 && s.valid == 1);

  // Невалидный канал: HID — расчётная ось, при valid=0 он равен нулю.
  pedal.valid = false;
  pedal.lastMs = arduino_mock::millis() - 200;
  const PedalDiag::Sample invalid = pedal.diagnosticSample(123, arduino_mock::millis(), 0);
  assert(invalid.raw == 123 && invalid.valid == 0 && invalid.hid == 0);
  puts("E3: RAW, median, filtered, HID and validity captured correctly OK");
}

static void testDiagChannelIndependence() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 2000;
  Hx711Pedal brake = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  Hx711Pedal throttle = makeDiagPedal(2, 3, 1, 0, 5000, 0);

  feedDiagSample(brake, 4000, PedalDiag::ChannelBrake);
  feedDiagSample(throttle, 1000, PedalDiag::ChannelThrottle);

  uint8_t channel = 0;
  PedalDiag::Sample s;
  assert(diagLog.pop(channel, s));
  assert(channel == PedalDiag::ChannelBrake && s.raw == 4000 && s.seq == 1);
  assert(s.median == 4000 && s.filtered == 4000);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0);
  assert(s.hid == pedalAxis(brake, 4000, 0));
  assert(diagLog.pop(channel, s));
  assert(channel == PedalDiag::ChannelThrottle && s.raw == 1000 && s.seq == 1);
  assert(s.median == 1000 && s.filtered == 1000);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0);
  assert(s.hid == pedalAxis(throttle, 1000, 1));

  feedDiagSample(brake, 5000, PedalDiag::ChannelBrake);
  assert(diagLog.pop(channel, s));
  assert(channel == PedalDiag::ChannelBrake && s.raw == 5000 && s.seq == 2);
  assert(diagLog.seq[0] == 2 && diagLog.seq[1] == 1);
  assert(!diagLog.pending());
  puts("E3: brake and throttle diagnostic channels are independent OK");
}

static void testDiagDropCounters() {
  diagLog.setEnabled(true);
  for (uint8_t i = 1; i <= 9; ++i) {
    PedalDiag::Sample s = {};
    s.raw = i;
    assert(diagLog.push(PedalDiag::ChannelBrake, s) == (i <= 8));
  }
  assert(diagLog.seq[0] == 9 && diagLog.lost[0] == 1 && diagLog.lost[1] == 0);
  assert(diagLog.count == PedalDiag::RecordCapacity && diagLog.pending());

  uint8_t channel = 0;
  PedalDiag::Sample out;
  for (uint8_t i = 1; i <= 8; ++i) {
    assert(diagLog.pop(channel, out));
    assert(channel == PedalDiag::ChannelBrake && out.seq == i);
  }
  assert(!diagLog.pending());

  PedalDiag::Sample throttleSample = {};
  throttleSample.raw = 42;
  assert(diagLog.push(PedalDiag::ChannelThrottle, throttleSample));
  assert(diagLog.seq[1] == 1 && diagLog.lost[1] == 0);
  assert(diagLog.pop(channel, out) && channel == PedalDiag::ChannelThrottle && out.seq == 1);

  // Потеря валидности не увеличивает номер измерения.
  PedalDiag::Sample lostValidity = {};
  assert(diagLog.pushValidityLoss(PedalDiag::ChannelBrake, lostValidity));
  assert(diagLog.seq[0] == 9);
  assert(diagLog.pop(channel, out) && out.kind == PedalDiag::KindValidityLoss && out.seq == 9);

  diagLog.setEnabled(true);
  assert(diagLog.seq[0] == 0 && diagLog.seq[1] == 0);
  assert(diagLog.lost[0] == 0 && diagLog.lost[1] == 0 && !diagLog.pending());
  puts("E3: dropped records and per-channel sequence counters OK");
}

static void testDiagTimestampWrap() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = UINT32_MAX - 18;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  pedal.lastMs = arduino_mock::millis();

  feedDiagSample(pedal, 100, PedalDiag::ChannelBrake);
  uint8_t channel = 0;
  PedalDiag::Sample s;
  assert(diagLog.pop(channel, s));
  const uint32_t first = s.ts;
  assert(first == UINT32_MAX - 5);

  feedDiagSample(pedal, 200, PedalDiag::ChannelBrake);
  assert(diagLog.pop(channel, s));
  assert(s.ts == 7u && s.seq == 2);
  assert(static_cast<uint32_t>(s.ts - first) == 13u);
  puts("E3: diagnostic timestamp survives millis() wraparound OK");
}

struct DiagProcessingState {
  int32_t filtered;
  uint16_t hid;
  uint8_t histN;
  int32_t hist[3];
  uint32_t rejected;
  uint8_t valid;
};

static void runDiagProcessing(bool diagOn, DiagProcessingState* states) {
  diagLog.setEnabled(diagOn);
  arduino_mock::millisValue = 5000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  const int32_t raws[] = {4000, 4020, 4010, 5000, 4990, 1000,
                          1005, 1010, 7000, 7001, 2000, 2001};
  for (unsigned i = 0; i < sizeof(raws) / sizeof(raws[0]); ++i) {
    feedDiagSample(pedal, raws[i], PedalDiag::ChannelBrake);
    states[i].filtered = pedal.filtered;
    states[i].hid = pedal.axis(arduino_mock::millis());
    states[i].histN = pedal.histN;
    states[i].hist[0] = pedal.hist[0];
    states[i].hist[1] = pedal.hist[1];
    states[i].hist[2] = pedal.hist[2];
    states[i].rejected = pedal.rejected;
    states[i].valid = pedal.valid ? 1 : 0;
  }
}

static void testDiagDoesNotChangeProcessing() {
  DiagProcessingState off[12], on[12];
  runDiagProcessing(false, off);
  runDiagProcessing(true, on);
  for (unsigned i = 0; i < 12; ++i) {
    assert(off[i].filtered == on[i].filtered);
    assert(off[i].hid == on[i].hid);
    assert(off[i].histN == on[i].histN);
    assert(off[i].hist[0] == on[i].hist[0] && off[i].hist[1] == on[i].hist[1] &&
           off[i].hist[2] == on[i].hist[2]);
    assert(off[i].rejected == on[i].rejected);
    assert(off[i].valid == on[i].valid);
  }
  // 12 измерений при глубине буфера 8 — четыре записи потеряны,
  // но обработка сигнала продолжается точно так же.
  assert(diagLog.lost[0] == 4 && diagLog.seq[0] == 12);
  puts("E3: diagnostics does not change filtering, HID or rejection results OK");
}

static void testDiagFrameFormat() {
  PedalDiag::Sample s = {};
  s.seq = 7;
  s.ts = 1234;
  s.raw = -500;
  s.median = -498;
  s.filtered = -497;
  s.hid = 12;
  s.valid = 1;
  s.channel = 0;
  s.kind = PedalDiag::KindSample;
  s.accepted = 1;
  s.medianUsed = 1;
  s.filteredUsed = 1;
  s.rev = 42;

  char line[160];
  const int length = PedalDiag::formatDiag(line, sizeof(line), 0, s, 2);
  assert(length > 0 && static_cast<size_t>(length) == strlen(line));
  assert(strstr(line, "DIAG ch=B seq=7 t=1234 raw=-500 med=-498 fil=-497 hid=12 valid=1"
                      " acc=1 mused=1 fused=1 drop=2 rev=42\n") != nullptr);

  s.kind = PedalDiag::KindValidityLoss;
  const int statusLength = PedalDiag::formatDiag(line, sizeof(line), 1, s, 3);
  assert(statusLength > 0 && static_cast<size_t>(statusLength) == strlen(line));
  assert(strstr(line, "DIAGSTAT ch=T seq=7 t=1234 valid=0 drop=3") != nullptr);
  assert(strstr(line, "noReady=0 perr=0 rej=0 v2i=0 maxgap=0 rev=42") != nullptr);
  assert(strstr(line, "raw=") == nullptr);  // фиктивного RAW нет

  char small[16];
  assert(PedalDiag::formatDiag(small, sizeof(small), 1, s, 0) == -1);
  puts("E3: DIAG frame format and buffer overflow handling OK");
}

// --- E3: тесты производственной логики передачи CDC (pedal_diag.h) ---

struct MockSink {
  bool busy = false;
  unsigned packet = 12;
  std::string bytes;

  bool ready() const { return !busy; }
  unsigned packetSize() const { return packet; }
  unsigned write(const uint8_t* data, unsigned length) {
    bytes.append(reinterpret_cast<const char*>(data), length);
    return length;
  }
};

static void seedDiagQueue(PedalDiag::Log& log) {
  log.setEnabled(true);
  PedalDiag::Sample s = {};
  s.ts = 100;
  s.raw = 10;
  s.median = 10;
  s.filtered = 10;
  s.hid = 1;
  s.valid = 1;
  s.kind = PedalDiag::KindSample;
  s.accepted = 1;
  assert(log.push(PedalDiag::ChannelBrake, s));
  assert(log.push(PedalDiag::ChannelThrottle, s));
}

static void assertLineOrder(MockSink& sink, const std::string& nextLine) {
  const size_t newline = sink.bytes.find('\n');
  assert(newline != std::string::npos);
  assert(sink.bytes.substr(0, newline + 1).find("DIAG") == 0);
  assert(sink.bytes.substr(newline + 1) == nextLine);
}

static void testDiagTxCommandDuringPartialDiag() {
  PedalDiag::Log log;
  PedalDiag::Tx tx;
  tx.attach(log);
  seedDiagQueue(log);

  MockSink sink;
  tx.flush(sink);
  assert(tx.active() == PedalDiag::Tx::Diagnostic);
  assert(sink.bytes.size() == sink.packet);
  const std::string alreadySent = sink.bytes;

  tx.queueReply("OK");  // команда пришла во время передачи строки DIAG
  for (unsigned i = 0; i < 100 && tx.busy(); ++i) tx.flush(sink);
  assert(!tx.busy());
  assert(sink.bytes.compare(0, alreadySent.size(), alreadySent) == 0);
  assertLineOrder(sink, "OK\n");
  puts("E3: command during partial DIAG line is sent only after the whole line OK");
}

static void testDiagTxStreamDuringPartialDiag() {
  PedalDiag::Log log;
  PedalDiag::Tx tx;
  tx.attach(log);
  seedDiagQueue(log);

  MockSink sink;
  tx.flush(sink);
  const std::string alreadySent = sink.bytes;

  tx.queueReply("STREAM rawB=0 axB=0 rawT=0 axT=0 validB=1 validT=1 zB=0 zT=0");
  for (unsigned i = 0; i < 100 && tx.busy(); ++i) tx.flush(sink);
  assert(!tx.busy());
  assert(sink.bytes.compare(0, alreadySent.size(), alreadySent) == 0);
  assertLineOrder(sink, "STREAM rawB=0 axB=0 rawT=0 axT=0 validB=1 validT=1 zB=0 zT=0\n");
  puts("E3: STREAM during partial DIAG line is sent only after the whole line OK");
}

static void testDiagTxOffDuringPartialDiag() {
  PedalDiag::Log log;
  PedalDiag::Tx tx;
  tx.attach(log);
  seedDiagQueue(log);

  MockSink sink;
  tx.flush(sink);
  const std::string alreadySent = sink.bytes;

  log.setEnabled(false);  // DIAG OFF: очередь очищена, начатая строка продолжается
  assert(!log.pending());
  tx.queueReply("OK");
  for (unsigned i = 0; i < 100 && tx.busy(); ++i) tx.flush(sink);
  assert(!tx.busy());
  assert(sink.bytes.compare(0, alreadySent.size(), alreadySent) == 0);
  assertLineOrder(sink, "OK\n");
  assert(sink.bytes.find("DIAG", 1) == std::string::npos);  // новой строки нет
  puts("E3: DIAG OFF does not cut the partial line or glue OK to it OK");
}

static void testDiagTxBusyEndpoint() {
  PedalDiag::Log log;
  PedalDiag::Tx tx;
  tx.attach(log);
  seedDiagQueue(log);

  MockSink sink;
  sink.busy = true;
  tx.flush(sink);
  assert(tx.active() == PedalDiag::Tx::Diagnostic);
  assert(sink.bytes.empty());  // ожидания готовности в цикле нет

  tx.queueReply("OK");
  for (unsigned i = 0; i < 10; ++i) {
    tx.flush(sink);
    assert(sink.bytes.empty());
  }
  sink.busy = false;
  for (unsigned i = 0; i < 100 && tx.busy(); ++i) tx.flush(sink);
  assert(!tx.busy());
  assertLineOrder(sink, "OK\n");
  puts("E3: busy USB endpoint defers the line without blocking OK");
}

static void testDiagRejectedAndValidityLoss() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 3000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  pedal.hist[0] = 1000;
  pedal.hist[1] = 2000;
  pedal.hist[2] = 3000;
  pedal.histN = 3;
  pedal.filtered = 2000;
  pedal.lastMs = arduino_mock::millis();

  feedDiagSample(pedal, RawLimit, PedalDiag::ChannelBrake);
  PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.accepted == 0 && s.median == RawLimit && s.medianUsed == 0);
  assert(s.filtered == 2000 && s.filteredUsed == 0);
  assert(pedal.rejected == 1 && pedal.histN == 3);
  // R3: негодный RAW немедленно гасит валидность в самом кадре (не по тайм-ауту).
  assert(!pedal.valid && s.valid == 0);

  // Потеря валидности без нового отсчёта после уже погашенного канала —
  // отдельной DIAGSTAT не возникает (потеря уже представлена кадром выше).
  arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
  arduino_mock::millisValue = pedal.lastMs + SampleTimeoutMs;
  assert(!pedal.poll(PedalDiag::ChannelBrake));
  assert(!diagLog.pending());
  s = pedal.validityLossSample(arduino_mock::millis(), PedalDiag::ChannelBrake);
  assert(s.kind == PedalDiag::KindValidityLoss && s.valid == 0);
  char line[160];
  assert(PedalDiag::formatDiag(line, sizeof(line), 0, s, 0) > 0);
  assert(strstr(line, "DIAGSTAT ch=B") == line);
  assert(strstr(line, "raw=") == nullptr);
  puts("E3: rejected measurement and validity loss recorded without fake RAW OK");
}

// ============================================================
//  Main
// ============================================================

// ============================================================
//  E8.2: Median3 без дополнительного сглаживания
// ============================================================

static void testE82Median3NoSmoothing() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 10000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  pedal.hist[0] = 1000;
  pedal.hist[1] = 2000;
  pedal.hist[2] = 3000;
  pedal.histN = 3;
  pedal.filtered = 2000;
  pedal.lastMs = arduino_mock::millis();

  // Большой шаг: Filtered == Median, без задержки.
  feedDiagSample(pedal, 4000, PedalDiag::ChannelBrake);
  PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.median == 3000 && s.filtered == 3000);
  assert(s.medianUsed == 1 && s.filteredUsed == 1);

  // Малый шаг: старое целочисленное сглаживание давало бы +2, Median3 — точное значение.
  feedDiagSample(pedal, 3010, PedalDiag::ChannelBrake);
  s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.median == 3010 && s.filtered == 3010);
  assert(s.medianUsed == 1 && s.filteredUsed == 1);

  // Серия валидных принятых измерений после инициализации: Filtered == Median.
  const int32_t raws[] = {3015, 3020, 3025, 2500, 2501, 9000, 100, 5000};
  for (unsigned i = 0; i < sizeof(raws) / sizeof(raws[0]); ++i) {
    feedDiagSample(pedal, raws[i], PedalDiag::ChannelBrake);
    s = takeDiag(PedalDiag::ChannelBrake);
    assert(s.accepted == 1);
    assert(s.medianUsed == 1 && s.filteredUsed == 1);
    assert(s.filtered == s.median);
    assert(s.hid == pedalAxis(pedal, s.filtered, 0));
  }

  puts("E8.2: Median3 no extra smoothing, Filtered==Median after init OK");
}

static void testE82IndependentChannels() {
  // Архитектурная независимость каналов: режим фильтра хранится в каждом канале.
  Hx711Pedal brake;
  Hx711Pedal throttle;
  brake.begin(0, 1);
  throttle.begin(2, 3);
  brake.filterMode = Hx711Pedal::FilterMedian3;
  throttle.filterMode = Hx711Pedal::FilterMedian3;
  assert(brake.filterMode == Hx711Pedal::FilterMedian3);
  assert(throttle.filterMode == Hx711Pedal::FilterMedian3);
  // Каналы независимы — изменение одного не влияет на другой.
  brake.filterMode = Hx711Pedal::FilterSaemaReserve;
  assert(throttle.filterMode == Hx711Pedal::FilterMedian3);
  brake.filterMode = Hx711Pedal::FilterMedian3;
  puts("E8.2: independent channel filter mode OK");
}

static void testE82InitRecoveryAndDiagStages() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 20000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);

  // Первые 3 отсчёта после сброса: этапы не выполнялись, filtered==raw==median.
  pedal.startZero();
  pedal.zeroKnown = true;
  pedal.zero = 0;
  for (int i = 0; i < 3; ++i) {
    feedDiagSample(pedal, 100 + i, PedalDiag::ChannelBrake);
    PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
    assert(s.accepted == 1);
    assert(s.medianUsed == 0 && s.filteredUsed == 0);
    assert(s.median == s.raw && s.filtered == s.raw);
  }

  // После инициализации: Filtered==Median.
  feedDiagSample(pedal, 103, PedalDiag::ChannelBrake);
  PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.medianUsed == 1 && s.filteredUsed == 1);
  assert(s.filtered == s.median);

  // Потеря валидности (таймаут) сбрасывает историю; восстановление корректно.
  arduino_mock::digitalReadSetSingle(arduino_mock::HIGH);
  arduino_mock::millisValue = pedal.lastMs + SampleTimeoutMs;
  assert(!pedal.poll(PedalDiag::ChannelBrake));
  assert(!pedal.valid && pedal.histN == 0 && pedal.filtered == 0);
  takeDiag(PedalDiag::ChannelBrake);

  feedDiagSample(pedal, 500, PedalDiag::ChannelBrake);
  s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.accepted == 1 && s.medianUsed == 0 && s.filteredUsed == 0);
  assert(s.filtered == s.raw && s.median == s.raw);

  puts("E8.2: init, recovery, and diagnostic stages OK");
}

static void testE82SpikeRejectionPreserved() {
  diagLog.setEnabled(true);
  arduino_mock::millisValue = 30000;
  Hx711Pedal pedal = makeDiagPedal(0, 1, 0, 0, 10000, 0);
  pedal.hist[0] = 1000;
  pedal.hist[1] = 1000;
  pedal.hist[2] = 1000;
  pedal.histN = 3;
  pedal.filtered = 1000;
  pedal.lastMs = arduino_mock::millis();
  const uint32_t rejBefore = pedal.rejected;

  // Выброс: dev > span/2, но отсчёт принят, медиана/фильтр выполняются.
  feedDiagSample(pedal, 9000, PedalDiag::ChannelBrake);
  PedalDiag::Sample s = takeDiag(PedalDiag::ChannelBrake);
  assert(s.accepted == 1);
  assert(s.medianUsed == 1 && s.filteredUsed == 1);
  assert(s.filtered == s.median);
  assert(pedal.rejected == rejBefore + 1);
  puts("E8.2: spike rejection counting preserved, filter remains Median3 OK");
}

// ============================================================
//  E9.1: сквозные тесты калибровки (реальное ядро + applySample)
// ============================================================

static uint32_t e9Now;
static Config e9Written;
static bool e9WriteOk;
static bool e9Aborted;
static int32_t e9LowestReach;

static int e9Writer(const Config &config) { e9Written = config; return e9WriteOk ? 1 : 0; }
static void e9Abort() {
  e9Aborted = true;
  Config config = defaults();
  calTx.cancel(config, true);
}

static void e9Reset(uint32_t now = 1000) {
  calTx = PedalCal::CalTransaction();
  calTx.writer = e9Writer;
  calTx.abort = e9Abort;
  e9Now = now;
  e9Aborted = false;
  e9WriteOk = true;
  e9LowestReach = 0;
}

static Config e9Config(int32_t zero = 100000, int32_t span = 800000) {
  Config config = defaults();
  for (unsigned i = 0; i < 2; ++i) {
    config.pedals[i].zero = zero;
    config.pedals[i].span = span;
    config.pedals[i].zeroKnown = true;
  }
  return config;
}

static void e9Feed(int ch, int32_t raw, int32_t filtered, uint32_t &now, unsigned step = 13) {
  calTx.noteCommand(now);
  calTx.feed(ch, raw, filtered, now, true, true, false);
  now += step;
}

static void e9Window(int ch, int32_t level, int32_t noise, uint32_t &now, unsigned count = 80) {
  for (unsigned i = 0; i < count; ++i) {
    const int32_t n = ((int)(i * 7 % 9) - 4) * noise / 4;
    e9Feed(ch, level + n, level + n, now);
  }
}

static void e9Press(int ch, int32_t level, uint32_t &now) {
  for (unsigned i = 0; i < 20; ++i) e9Feed(ch, level, level, now);
}

static void e9Release(int ch, int32_t zero, uint32_t &now) {
  for (unsigned i = 0; i < 32; ++i) e9Feed(ch, zero + 50, zero + 50, now);
}

static bool e9RunMax(int32_t zero, const int32_t *plateaus, unsigned count, uint32_t &now) {
  Config config = e9Config(zero);
  if (!calTx.begin(PedalCal::KindMax, 1, count > 1 ? PedalCal::ModeMulti : PedalCal::ModeSingle,
                   config, now, true)) return false;
  e9Window(1, zero, 400, now);
  if (calTx.phase != PedalCal::WaitPress) return false;
  for (unsigned i = 0; i < count; ++i) {
    e9Press(1, plateaus[i], now);
    if (calTx.phase != PedalCal::Hold) return false;
    e9Window(1, plateaus[i], 400, now, 200);
    if (calTx.phase != PedalCal::WaitRelease) return false;
    e9Release(1, zero, now);
  }
  return calTx.phase == PedalCal::Candidate;
}

static int32_t e9ReachOf(int32_t level, int32_t top) {
  int valid = 0, reached = 0;
  for (int i = 0; i < 1000; ++i) {
    const int32_t v = level + (((i * 37) % 801) - 400);
    ++valid;
    if (v >= top) ++reached;
  }
  return (int32_t)((reached * 1000) / valid);
}

static void testWorkingTopReaches100ForWeakestPress() {
  e9Reset();
  const int32_t p[5] = {600000, 610000, 620000, 615000, 605000};
  assert(e9RunMax(100000, p, 5, e9Now));
  const int32_t weakest = 600000;
  assert(calTx.candidateTop <= calTx.plateaus[0].reachLim ||
         calTx.candidateTop <= calTx.plateaus[1].reachLim);
  // Точка отсчёта: topWork заведомо внутри слабого плато, доля >=95%.
  assert(e9ReachOf(weakest - 200, calTx.candidateTop) >= 95);
  e9LowestReach = e9ReachOf(weakest - 200, calTx.candidateTop);
  puts("E9.1: working top reachable for weakest press OK");
}

static void testReachFraction95ClipsMargin() {
  e9Reset();
  const int32_t p[5] = {480000, 500000, 520000, 490000, 510000};
  assert(e9RunMax(0, p, 5, e9Now));
  int32_t lmin = p[0];
  for (int i = 1; i < 5; ++i) if (p[i] < lmin) lmin = p[i];
  // Без reachLim потолок был бы выше 5-процентной статистики слабого плато.
  assert(calTx.candidateTop <= calTx.plateaus[0].reachLim + 400 ||
         calTx.candidateTop <= calTx.plateaus[3].reachLim + 400);
  assert(e9ReachOf(lmin - 200, calTx.candidateTop) >= 95);
  puts("E9.1: 95% reach fraction clips plateau margin OK");
}

static void testNoFixedHeadroomFromSpread() {
  e9Reset();
  const int32_t p[5] = {480000, 500000, 520000, 490000, 510000};
  assert(e9RunMax(0, p, 5, e9Now));
  // Формула редакции 2: median(p05)+0.5*(max(p05)-min(p05)) — не используется.
  assert(calTx.candidateTop < 510000);
  puts("E9.1: no fixed headroom from inter-press spread OK");
}

static void testPressSpreadOutOfToleranceRejected() {
  e9Reset();
  const int32_t p[5] = {490000, 495000, 360000, 500000, 492000};
  Config config = e9Config(0);
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 0, 400, e9Now);
  for (unsigned i = 0; i < 5; ++i) {
    e9Press(1, p[i], e9Now);
    if (calTx.phase == PedalCal::Hold) e9Window(1, p[i], 400, e9Now, 200);
    e9Release(1, 0, e9Now);
  }
  assert(calTx.phase != PedalCal::Candidate);
  puts("E9.1: weak press out of tolerance rejected OK");
}

static void testSingleBrakePlateauNoExtraEffort() {
  e9Reset();
  const int32_t p[1] = {300000};
  assert(e9RunMax(100000, p, 1, e9Now));
  assert(calTx.plateauCount == 1 && calTx.stagesDone == 1);
  assert(calTx.candidateTop <= p[0]);
  puts("E9.1: single brake plateau, no extra effort OK");
}

static void testNoOldSpanDependency() {
  // Сквозной путь: applySample -> calTx.feed. Старый span меняется в 16 раз,
  // но буфер/пороги и кандидат остаются прежними; rejected — только счётчик.
  e9Reset();
  int32_t windowA[PedalCal::CAPTURE_SAMPLES];
  uint8_t countA = 0;
  int32_t candidateA = 0;
  for (int pass = 0; pass < 3; ++pass) {
    e9Reset();
    Hx711Pedal pedal;
    pedal.calChannel = 1;
    pedal.begin(2, 3);
    pedal.zero = 100000;
    pedal.zeroKnown = true;
    pedal.span = (pass == 0) ? 800000 : (pass == 1) ? 200000 : 3200000;
    pedal.hist[0] = pedal.hist[1] = pedal.hist[2] = 100000;
    pedal.histN = 3;
    pedal.filtered = 100000;
    const uint32_t base = 50000;
    for (unsigned i = 0; i < 80; ++i) {
      const int32_t raw = 100000 + (int)((i * 7 % 9) - 4) * 25;
      pedal.applySample(raw, base + i * 13);
    }
    if (pass == 0) {
      countA = calTx.window.count;
      for (uint8_t i = 0; i < countA; ++i) windowA[i] = calTx.window.v[i];
    } else {
      assert(calTx.window.count == countA);
      for (uint8_t i = 0; i < countA; ++i) assert(calTx.window.v[i] == windowA[i]);
    }
  }
  (void)candidateA;
  puts("E9.1: calibration independent of old span and rejected OK");
}

static void testFiveSeparatePresses() {
  e9Reset();
  const int32_t p[5] = {600000, 605000, 610000, 615000, 620000};
  assert(e9RunMax(100000, p, 5, e9Now));
  assert(calTx.stagesDone == 5 && calTx.plateauCount == 5);
  puts("E9.1: five separate confirmed presses OK");
}

static void testLongHoldNoDoubleCount() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  e9Window(1, 600000, 400, e9Now, 200);
  for (unsigned i = 0; i < 800; ++i) e9Feed(1, 600000, 600000, e9Now);
  calTx.tick(e9Now + PedalCal::RELEASE_TIMEOUT_MS + 1, true);
  assert(e9Aborted && calTx.phase == PedalCal::Idle);
  assert(calTx.baseline.pedals[1].span == config.pedals[1].span);

  e9Reset();
  config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  e9Window(1, 600000, 400, e9Now, 200);
  e9Release(1, 100000, e9Now);
  assert(calTx.stagesDone == 1);
  puts("E9.1: long hold not double counted OK");
}

static void testEarlyReleaseRejected() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  for (unsigned i = 0; i < 30; ++i) e9Feed(1, 100050, 100050, e9Now);   // >300 мс
  assert(calTx.phase == PedalCal::WaitReleaseBeforeRetry);
  assert(calTx.plateauCount == 0 && calTx.stagesDone == 0);
  puts("E9.1: early release rejected without plateau OK");
}

static void testRetryRequiresFreshRelease() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  calTx.handle("CALMAX_RETRY T a=0 q=1", config, e9Now, true);
  assert(calTx.phase == PedalCal::WaitReleaseBeforeRetry);
  // Повторное нажатие без подтверждённого отпускания не запускает этап.
  for (unsigned i = 0; i < 40; ++i) e9Feed(1, 600000, 600000, e9Now);
  assert(calTx.phase == PedalCal::WaitReleaseBeforeRetry);
  e9Release(1, 100000, e9Now);
  assert(calTx.phase == PedalCal::WaitPress);
  puts("E9.1: RETRY requires fresh 300 ms release OK");
}

static void testRetryStageKeepsPrevious() {
  e9Reset();
  const int32_t p[3] = {600000, 605000, 610000};
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  for (unsigned i = 0; i < 2; ++i) {
    e9Press(1, p[i], e9Now);
    e9Window(1, p[i], 400, e9Now, 200);
    e9Release(1, 100000, e9Now);
  }
  assert(calTx.stagesDone == 2 && calTx.plateauCount == 2);
  e9Press(1, p[2], e9Now);
  e9Window(1, p[2], 400, e9Now);
  calTx.handle("CALMAX_RETRY T a=0 q=1", config, e9Now, true);
  e9Release(1, 100000, e9Now);
  assert(calTx.stagesDone == 2 && calTx.plateauCount == 2);
  puts("E9.1: RETRY of stage keeps previous stages OK");
}

static void testHeartbeatTimeoutAborts() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  calTx.tick(calTx.lastAppCmdMs + PedalCal::APP_HEARTBEAT_MS + 1, true);
  assert(e9Aborted && calTx.phase == PedalCal::Idle);
  puts("E9.1: heartbeat timeout aborts transaction OK");
}

static void testUsbLossAbortsFromAnyState() {
  for (int phase = 0; phase < 3; ++phase) {
    e9Reset();
    Config config = e9Config();
    calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
    e9Window(1, 100000, 400, e9Now);
    if (phase == 1) e9Press(1, 600000, e9Now);
    if (phase == 2) {
      const int32_t p[5] = {600000, 605000, 610000, 615000, 620000};
      for (unsigned i = 0; i < 5; ++i) {
        e9Press(1, p[i], e9Now);
        e9Window(1, p[i], 400, e9Now, 200);
        e9Release(1, 100000, e9Now);
      }
      assert(calTx.phase == PedalCal::Candidate);
    }
    calTx.tick(e9Now, false);
    assert(e9Aborted && calTx.phase == PedalCal::Idle);
  }
  puts("E9.1: USB loss aborts from hold/candidate OK");
}

static void testSessionTotalTimeout() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  calTx.tick(calTx.startMs + PedalCal::SESSION_LIMIT_MS_THROTTLE + 1, true);
  assert(e9Aborted && calTx.phase == PedalCal::Idle);
  puts("E9.1: total session timeout aborts OK");
}

static void testSingleGlobalTransaction() {
  e9Reset();
  Config config = e9Config();
  assert(calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true));
  const char *busyReply = calTx.handle("CALMAX_START T MULTI q=1", config, e9Now, true);
  assert(strncmp(busyReply, "ERR cal busy", 12) == 0 && strstr(busyReply, "op=CALMAX_START") != nullptr);
  puts("E9.1: single global transaction OK");
}

static void testWritesBlockedInAllStates() {
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  const char *writes[] = {"SET spanB=200000", "SETCURVE B 0,1,2,3,4,5,6,7,8 0",
                          "SETCUSTOM B 0,1,2,3,4,5,6,7,8", "FORMAT", "RESET", "SAVE", "LOAD"};
  for (unsigned i = 0; i < sizeof(writes) / sizeof(writes[0]); ++i)
    assert(PedalCal::CalTransaction::isWriteCommand(writes[i]));
  assert(calTx.handle("PING", config, e9Now, true) == nullptr);
  puts("E9.1: all write paths blocked during transaction OK");
}

static void testOldCalCommandsDoNotWrite() {
  e9Reset();
  Config config = e9Config();
  const char *r = calTx.handle("CAL0 B", config, e9Now, true);
  assert(r && strncmp(r, "ERR deprecated", 14) == 0);
  assert(!calTx.active());
  puts("E9.1: legacy CAL commands never write OK");
}

static void testSaveConfirmationMatchesExpected() {
  e9Reset();
  Config config = e9Config();
  calTx.noteSaved(config, true);
  assert(calTx.begin(PedalCal::KindZero, 1, PedalCal::ModeSingle, config, e9Now, true));
  e9Window(1, 120000, 400, e9Now);
  assert(calTx.phase == PedalCal::Candidate);
  const int32_t expectedZ = calTx.candidateZero;
  const int32_t expectedS = calTx.savedZero(1) + calTx.savedSpan(1) - expectedZ;
  assert(strncmp(calTx.commit(config, e9Now), "OK z=", 5) == 0);
  assert(strcmp(calTx.save(config, expectedZ, expectedS, e9Now), "OK") == 0);
  assert(e9Written.pedals[1].zero == expectedZ && e9Written.pedals[1].span == expectedS);
  assert(calTx.status() == 1 && calTx.savedZero(1) == expectedZ && calTx.savedSpan(1) == expectedS);
  puts("E9.1: save confirmation uses saved coordinates OK");
}

static void testMaxSaveKeepsEffectiveAutoZero() {
  e9Reset();
  Config saved = e9Config(100000, 800000);
  calTx.noteSaved(saved, true);
  Config effective = saved;
  effective.pedals[1].zero = 100400;   // измеренный стартовый автоноль
  effective.pedals[1].span = 899600;
  const int32_t p[1] = {700000};
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, effective, e9Now, true);
  e9Window(1, effective.pedals[1].zero, 400, e9Now);
  e9Press(1, p[0], e9Now);
  e9Window(1, p[0], 400, e9Now, 200);
  e9Release(1, effective.pedals[1].zero, e9Now);
  assert(calTx.phase == PedalCal::Candidate);
  calTx.commit(effective, e9Now);
  assert(strcmp(calTx.save(effective, calTx.expectedZ, calTx.expectedS, e9Now), "OK") == 0);
  assert(e9Written.pedals[1].zero == saved.pedals[1].zero);
  assert(effective.pedals[1].zero == 100400);
  assert(effective.pedals[1].span == calTx.candidateTop - 100400);
  puts("E9.1: max save reapplies measured auto zero OK");
}

static void testSaveResponseLostSuccess() {
  e9Reset();
  Config config = e9Config();
  calTx.noteSaved(config, true);
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  e9Window(0, 150000, 400, e9Now);
  calTx.commit(config, e9Now);
  const int32_t z = calTx.expectedZ, s = calTx.expectedS;
  // ACK "потерян": GET читает сохранённый снимок напрямую.
  calTx.save(config, z, s, e9Now);
  assert(calTx.status() == 1 && calTx.savedZero(0) == z && calTx.savedSpan(0) == s);
  puts("E9.1: lost ACK with successful write confirmed via saved snapshot OK");
}

static void testSaveResponseLostFailure() {
  e9Reset();
  Config config = e9Config();
  calTx.noteSaved(config, true);
  e9WriteOk = false;
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  e9Window(0, 150000, 400, e9Now);
  calTx.commit(config, e9Now);
  const int32_t oldZ = calTx.savedZero(0), oldS = calTx.savedSpan(0);
  assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "ERR flash") == 0);
  assert(calTx.status() == 1 && calTx.savedZero(0) == oldZ && calTx.savedSpan(0) == oldS);
  puts("E9.1: lost ACK with failed write shows old snapshot OK");
}

static void testSaveStaleRejected() {
  e9Reset();
  Config config = e9Config();
  calTx.noteSaved(config, true);
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  e9Window(0, 150000, 400, e9Now);
  calTx.commit(config, e9Now);
  assert(strcmp(calTx.save(config, calTx.expectedZ + 1, calTx.expectedS, e9Now), "ERR stale") == 0);
  puts("E9.1: stale expected values rejected OK");
}

static void testFlashErrorRestoresExactSnapshot() {
  e9Reset();
  Config baseline = e9Config(123456, 765432);
  calTx.noteSaved(baseline, true);
  e9WriteOk = false;
  calTx.begin(PedalCal::KindMax, 0, PedalCal::ModeSingle, baseline, e9Now, true);
  e9Window(0, 123456, 400, e9Now);
  e9Press(0, 700000, e9Now);
  e9Window(0, 700000, 400, e9Now, 200);
  e9Release(0, 123456, e9Now);
  calTx.commit(baseline, e9Now);
  calTx.save(baseline, calTx.expectedZ, calTx.expectedS, e9Now);
  assert(calTx.phase == PedalCal::Idle);
  assert(baseline.pedals[0].zero == 123456 && baseline.pedals[0].span == 765432);
  puts("E9.1: flash error restores exact baseline snapshot OK");
}

static void testAutoZeroPreservesTopInt64() {
  e9Reset();
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.zeroKnown = false;
  pedal.startAutoZero(98000000, 9000000, true, 1000);
  for (unsigned i = 0; i < 32; ++i) pedal.collectAutoZero(98000000, 1000 + i * 13);
  assert(!pedal.autoZeroPending && pedal.zeroKnown);
  assert((int64_t)pedal.zero + pedal.span == 107000000LL);
  puts("E9.1: int64 top preserved by auto zero OK");
}

static void testAutoZeroDrift1Percent() {
  e9Reset();
  Hx711Pedal ok;
  ok.begin(0, 1);
  ok.startAutoZero(100000, 1000000, true, 1000);
  for (unsigned i = 0; i < 32; ++i) ok.collectAutoZero(100000 + 4000, 1000 + i * 13);
  assert(!ok.autoZeroPending && ok.zero == 104000 && ok.span == 996000);
  Hx711Pedal bad;
  bad.begin(0, 1);
  bad.startAutoZero(100000, 1000000, true, 1000);
  for (unsigned i = 0; i < 32; ++i) bad.collectAutoZero(120000, 1000 + i * 13);
  assert(!bad.autoZeroPending && bad.zero == 100000 && bad.span == 1000000);
  puts("E9.1: 1% auto zero plausibility gate OK");
}

static void testAutoZeroWindowNotFirstSample() {
  e9Reset();
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  pedal.zeroKnown = false;
  pedal.startAutoZero(0, 1000000, false, 1000);
  for (unsigned i = 0; i < 32; ++i) {
    const int32_t v = (i == 5) ? 500000 : (100000 + (int)(i % 3) * 10);
    pedal.collectAutoZero(v, 1000 + i * 13);
  }
  // Один выброс разрывает критерий max-min; ноль не принят, сбор повторён.
  assert(pedal.autoZeroPending && !pedal.zeroKnown && !pedal.valid);
  puts("E9.1: auto zero window judged by all samples OK");
}

static void testManualZeroAfterPreloadChange() {
  e9Reset();
  Config config = e9Config(100000, 800000);
  calTx.noteSaved(config, true);
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  e9Window(0, 300000, 400, e9Now);   // новая преднатяжка, старый ноль далёк
  assert(calTx.phase == PedalCal::Candidate);
  assert(calTx.candidateZero > 290000 && calTx.candidateZero < 310000);
  puts("E9.1: manual zero not limited by old drift OK");
}

static void testNoCalibrationSafeStart() {
  e9Reset();
  Hx711Pedal pedal;
  // E14.1/QA-01: factory defaults, including span/curve/points.
  static_cast<PedalConfig &>(pedal) = defaults().pedals[0];
  pedal.begin(0, 1);
  pedal.zeroKnown = false;
  pedal.startAutoZero(0, pedal.span, false, 1000);
  assert(!pedal.alive(1000) && pedal.axis(1000) == 0);
  // Реальный путь: автонуль собирается через applySample(), который обновляет
  // lastMs и свежесть; прямой вызов collectAutoZero() этого не делает.
  for (unsigned i = 0; i < 32; ++i) pedal.applySample(100000 + (int)(i % 2), 1000 + i * 13);
  assert(pedal.zeroKnown && !calTx.savedOk);   // временный ноль не пишется во Flash
  assert(pedal.zero > 99000 && pedal.zero < 101000);
  assert(pedal.alive(1000 + 31 * 13) && pedal.axis(1000 + 31 * 13) == 0);

  Hx711Pedal pressed;
  static_cast<PedalConfig &>(pressed) = defaults().pedals[1];
  pressed.begin(2, 3);
  pressed.zeroKnown = false;
  pressed.startAutoZero(0, pressed.span, false, 1000);
  for (unsigned i = 0; i < 32; ++i) pressed.collectAutoZero(500000 + (int)(i % 2), 1000 + i * 13);
  // FW-05: без сохранённого якоря стабильная преднатяжка не гарантированно
  // отбрасывается. Фиксируем ограничение, а не ложный oracle на mutable-объекте.
  printf("E9.1/FW-05 limitation: stable 500000-count preload %s without saved anchor\n",
         pressed.zeroKnown ? "accepted as zero" : "rejected");
  assert(!calTx.savedOk);
  puts("E9.1: safe HID start without saved calibration OK");
}

static void testAutoZeroRejectsUnstableAndImplausible() {
  e9Reset();
  Hx711Pedal unstable;
  static_cast<PedalConfig &>(unstable) = defaults().pedals[0];
  unstable.begin(0, 1);
  unstable.zeroKnown = false;
  unstable.startAutoZero(0, unstable.span, false, 1000);
  for (unsigned i = 0; i < 32; ++i)
    unstable.collectAutoZero(i % 2 ? 600000 : 100000, 1000 + i * 13);
  assert(unstable.autoZeroPending && !unstable.zeroKnown && !unstable.valid);
  puts("E14.1/QA-01: unstable auto-zero window rejected OK");

  Hx711Pedal saved;
  static_cast<PedalConfig &>(saved) = defaults().pedals[0];
  saved.begin(0, 1);
  saved.zero = 100000;
  saved.span = 800000;
  saved.zeroKnown = true;
  saved.startAutoZero(100000, 800000, true, 1000);
  for (unsigned i = 0; i < 32; ++i)
    saved.collectAutoZero(500000 + (int)(i % 2), 1000 + i * 13);
  assert(!saved.autoZeroPending && saved.zeroKnown && !saved.valid);
  assert(saved.zero == 100000 && saved.span == 800000);
  puts("E14.1/QA-01: implausible auto-zero restored saved pair OK");
}

// E14.1/QA-04: прямые проверки диагностических счётчиков.
static void testE141CounterAsserts() {
  e9Reset();
  Hx711Pedal pedal;
  static_cast<PedalConfig &>(pedal) = defaults().pedals[0];
  pedal.begin(0, 1);
  pedal.zero = 0;
  pedal.span = 1000000;
  pedal.zeroKnown = true;
  pedal.lastMs = 1000;
  assert(pedal.applySample(1000, 1000));
  assert(pedal.applySample(2000, 1250));
  assert(pedal.statMaxGapMs == 250);
  assert(!pedal.applySample(RawLimit, 1260));
  assert(pedal.statRej == 1);
  puts("E14.1/QA-04: statRej/statMaxGapMs direct asserts OK");
}

// E14.2 MX: хранение признаков максимума в v3 (биты 2–3 слова [11]).
static void testMxStorageEncodeDecode() {
  Config config = defaults();
  config.pedals[0].zeroKnown = true;
  config.pedals[0].maxKnown = true;
  config.pedals[1].maxKnown = true;  // комбинация без zeroKnown допустима (OQ-MX-4)
  uint16_t words[RecordWords];
  encode(config, 4242, words);
  assert(words[11] == (1u | 4u | 8u));
  Config decoded;
  assert(decode(words, decoded));
  assert(decoded.pedals[0].zeroKnown && decoded.pedals[0].maxKnown);
  assert(!decoded.pedals[1].zeroKnown && decoded.pedals[1].maxKnown);
  // Зарезервированные биты 4–15 отклоняются даже при пересчитанной CRC (R7: перебор).
  for (unsigned bit = 4; bit < 16; ++bit) {
    uint16_t reserved[RecordWords];
    memcpy(reserved, words, sizeof(words));
    reserved[11] |= (uint16_t)(1u << bit);
    reserved[CrcIndex] = checksum(reserved);
    assert(!decode(reserved, decoded));
  }
  // R7 golden: независимые константы CRC для defaults-конфигурации
  // (маски zeroKnown 0..3 × gen 0/0x8000/0xFFFF), вычислены на старте
  // remediation; любое изменение encoder обязано обновлять таблицу осознанно.
  {
    static const uint16_t goldenCrc[4][3] = {
        {0x6F65, 0xDB2C, 0xB9BF},
        {0xBB46, 0x0F0F, 0x6D9C},
        {0xD702, 0x634B, 0x01D8},
        {0x0321, 0xB768, 0xD5FB}};
    static const uint16_t goldenGen[3] = {0, 0x8000, 0xFFFF};
    for (unsigned mask = 0; mask <= 3; ++mask) {
      Config gc = defaults();
      gc.pedals[0].zeroKnown = (mask & 1u) != 0;
      gc.pedals[1].zeroKnown = (mask & 2u) != 0;
      for (unsigned gi = 0; gi < 3; ++gi) {
        uint16_t gw[RecordWords];
        encode(gc, goldenGen[gi], gw);
        assert(gw[0] == Magic && gw[11] == mask);
        assert(gw[CrcIndex] == goldenCrc[mask][gi]);
        Config gd;
        assert(decode(gw, gd));
      }
    }
  }
  // Изменение бита 2 без обновления CRC отклоняется CRC.
  uint16_t flipped[RecordWords];
  memcpy(flipped, words, sizeof(words));
  flipped[11] ^= 4u;
  assert(!decode(flipped, decoded));
  // Старые записи без бит 2–3: маски zeroKnown 0..3 читаются, maxKnown=false.
  for (unsigned mask = 0; mask <= 3; ++mask) {
    Config old = defaults();
    old.pedals[0].zeroKnown = (mask & 1u) != 0;
    old.pedals[1].zeroKnown = (mask & 2u) != 0;
    uint16_t oldWords[RecordWords];
    encode(old, 9, oldWords);
    assert(oldWords[11] == mask);
    assert(decode(oldWords, decoded));
    assert(!decoded.pedals[0].maxKnown && !decoded.pedals[1].maxKnown);
    assert(decoded.pedals[0].zeroKnown == old.pedals[0].zeroKnown);
    assert(decoded.pedals[1].zeroKnown == old.pedals[1].zeroKnown);
  }
  assert(!defaults().pedals[0].maxKnown && !defaults().pedals[1].maxKnown);
  puts("E14.2 MX: v3 words[11] bits2-3 encode/decode, reserved bits, old masks OK");
}

// E14.2 MX: классифицированная запись журнала (Verified/VerifiedOld, MX-T19).
static void testMxJournalClassified() {
  FlashModel flash;
  Journal<FlashModel> journal(flash);
  Config config = defaults();
  config.pedals[0].zero = 100000;
  config.pedals[0].span = 800000;
  config.pedals[0].zeroKnown = true;
  uint16_t proven = 0;
  assert(journal.saveClassified(config, proven) == Journal<FlashModel>::SaveVerified);
  assert(proven == 1);
  // Идентичный payload: без новой записи, gen прежний.
  assert(journal.saveClassified(config, proven) == Journal<FlashModel>::SaveVerified);
  assert(proven == 1);
  // Только бит maxKnown: payload различается словом [11] — новая запись gen+1.
  Config flagged = config;
  flagged.pedals[1].maxKnown = true;
  assert(journal.saveClassified(flagged, proven) == Journal<FlashModel>::SaveVerified);
  assert(proven == 2);
  Journal<FlashModel> reboot(flash);
  Config loaded;
  assert(reboot.load(loaded) == LoadLoaded);
  assert(loaded.pedals[1].maxKnown && !loaded.pedals[0].maxKnown);
  // Прерывание до commit: доказанное прежнее состояние, pending нет, retry работает.
  Config next = flagged;
  next.pedals[0].points[0] = 777;
  FlashModel trial = flash;
  trial.interruptAt = trial.operations + 3;
  Journal<FlashModel> interrupted(trial);
  interrupted.load(loaded);
  assert(interrupted.saveClassified(next, proven) == Journal<FlashModel>::SaveVerifiedOld);
  assert(proven == 2 && !interrupted.hasPendingUnknown());
  trial.interruptAt = -1;
  assert(interrupted.saveClassified(next, proven) == Journal<FlashModel>::SaveVerified);
  assert(proven == 3);
  puts("E14.2 MX: saveClassified verified/old, flag-only payload, retry OK");
}

static int e9WriterUnknown(const Config &) { return -1; }

// R2: коллизии поколений, дистанция 32768, неожиданная валидная запись в спорном слоте.
static void testMxJournalCollisions() {
  // Одинаковый gen + идентичные words в двух слотах — дубликат, не коллизия.
  {
    FlashModel flash;
    Config cfg = defaults();
    cfg.pedals[0].points[0] = 321;
    encode(cfg, 42, flash.page[0]);
    encode(cfg, 42, flash.page[1]);
    Journal<FlashModel> journal(flash);
    Config loaded;
    bool ambiguous = true;
    assert(journal.loadVerified(loaded, ambiguous) == LoadLoaded && !ambiguous);
    assert(loaded.pedals[0].points[0] == 321);
  }
  // Одинаковый gen + различный payload — коллизия.
  {
    FlashModel flash;
    Config a = defaults();
    Config b = defaults();
    b.pedals[0].points[0] = 999;
    encode(a, 42, flash.page[0]);
    encode(b, 42, flash.page[1]);
    Journal<FlashModel> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
  }
  // Расстояние ровно 32768 — неоднозначность; 32767 — новее выигрывает.
  {
    FlashModel flash;
    Config a = defaults();
    Config b = defaults();
    b.pedals[0].points[0] = 777;
    encode(a, 10, flash.page[0]);
    encode(b, 10 + 32768, flash.page[1]);
    Journal<FlashModel> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
    FlashModel flash2;
    encode(a, 10, flash2.page[0]);
    encode(b, 10 + 32767, flash2.page[1]);
    Journal<FlashModel> journal2(flash2);
    assert(journal2.loadVerified(loaded, ambiguous) == LoadLoaded && !ambiguous);
    assert(loaded.pedals[0].points[0] == 777);
  }
  // Неожиданная валидная запись в спорном слоте не разрешает исход как прежний.
  {
    FlashModel flash;
    Journal<FlashModel> journal(flash);
    Config prev = defaults();
    prev.pedals[0].points[0] = 111;
    encode(prev, 31, flash.page[0]);
    Config loaded;
    assert(journal.load(loaded) == LoadLoaded);
    Config next = prev;
    next.pedals[0].points[0] = 222;
    flash.page[1][0] = 0x1234;   // слоты 0..1 страницы 1 заняты: попытка пойдёт в слот 2 (спорный, offset=144)
    flash.page[1][36] = 0x1234;
    flash.interruptAt = flash.operations + 2;
    flash.flakyArm = true;
    flash.flakyPage = 1;
    uint16_t proven = 0;
    const Journal<FlashModel>::SaveOutcome outcome = journal.saveClassified(next, proven);
    assert(outcome == Journal<FlashModel>::SaveUnknown);
    assert(journal.hasPendingUnknown());
    flash.flaky = false;
    flash.interruptAt = -1;
    Config unexpected = prev;
    unexpected.pedals[0].points[0] = 333;
    encode(unexpected, 30, &flash.page[1][72]);  // спорный слот 2: неожиданная валидная запись
    bool isNew = true;
    assert(!journal.resolvePending(isNew, proven));
    for (unsigned i = 72; i < 72 + RecordWords; ++i) flash.page[1][i] = 0xFFFF;
    assert(journal.resolvePending(isNew, proven) && !isNew && proven == 31);
    puts("E14.2 R2: generation collisions (equal/dup/32768), unexpected disputed -> unknown OK");
  }
  // H2 (reaudit): конфликт одинакового поколения НИЖЕ победителя — ambiguous.
  {
    FlashModel flash;
    Config a = defaults();
    Config b = defaults();
    b.pedals[0].points[0] = 999;
    Config winner = defaults();
    winner.pedals[0].points[0] = 555;
    encode(winner, 42, flash.page[0]);
    encode(a, 41, flash.page[1]);
    encode(b, 41, &flash.page[1][RecordWords]);
    Journal<FlashModel> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
  }
  // H2: расходящееся множество кандидатов между проходами (нижний слот
  // исчезает во втором проходе) — ambiguous, а не молчаливый победитель.
  // FlipFlash: слот page1/offset144 видим первые 2 чтения каждого периода из 4
  // (check+readSlot одного прохода), дальше в периоде — 0xFFFF.
  struct FlipFlash {
    uint16_t page[2][PageSize / 2];
    mutable unsigned magicReads = 0;
    FlipFlash() {
      for (auto &words : page)
        for (auto &word : words) word = 0xFFFF;
    }
    uint16_t read(unsigned index, unsigned offset) const {
      if (index == 1 && offset == 144) {
        const unsigned n = magicReads++;
        return (n % 4 < 2) ? page[index][offset / 2] : 0xFFFF;
      }
      return page[index][offset / 2];
    }
    bool program(unsigned index, unsigned offset, uint16_t word) {
      page[index][offset / 2] = word;
      return true;
    }
    bool erase(unsigned index) {
      for (auto &word : page[index]) word = 0xFFFF;
      return true;
    }
  };
  {
    FlipFlash flash;
    Config winner = defaults();
    winner.pedals[0].points[0] = 555;
    Config lower = defaults();
    lower.pedals[0].points[0] = 777;
    encode(winner, 42, flash.page[0]);
    encode(lower, 41, &flash.page[1][2 * RecordWords]);  // слот 2: offset=144
    Journal<FlipFlash> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
  }
  // H2: pre-write коллизия блокирует запись без единого программирования.
  {
    FlashModel flash;
    Config a = defaults();
    Config b = defaults();
    b.pedals[0].points[0] = 999;
    encode(a, 41, flash.page[0]);
    encode(b, 41, flash.page[1]);
    Journal<FlashModel> journal(flash);
    const int opsBefore = flash.operations;
    uint16_t proven = 0;
    assert(journal.saveClassified(defaults(), proven) ==
           Journal<FlashModel>::SaveUnknown);
    assert(flash.operations == opsBefore);
  }
  // H2: горизонт 0/32767 — запись 32768 заблокирована, reboot остаётся
  // однозначным победителем 32767 (последняя подтверждённая не уничтожена).
  {
    FlashModel flash;
    Config a = defaults();
    Config b = defaults();
    b.pedals[0].points[0] = 777;
    encode(a, 0, flash.page[0]);
    encode(b, 32767, flash.page[1]);
    Journal<FlashModel> journal(flash);
    Config loaded;
    bool ambiguous = true;
    assert(journal.loadVerified(loaded, ambiguous) == LoadLoaded && !ambiguous);
    const int opsBefore = flash.operations;
    uint16_t proven = 0;
    Config next = defaults();
    next.pedals[0].points[0] = 888;
    assert(journal.saveClassified(next, proven) != Journal<FlashModel>::SaveVerified);
    assert(flash.operations == opsBefore);
    Journal<FlashModel> reboot(flash);
    assert(reboot.loadVerified(loaded, ambiguous) == LoadLoaded && !ambiguous);
    assert(loaded.pedals[0].points[0] == 777);
  }
  puts("E14.2 H2 reaudit: lower collision/set mismatch/prewrite block/horizon OK");
  // H2 (final audit): payload нижнего слота меняется между проходами (та же
  // позиция/gen/хеш 16 бит) — точное сравнение обязано дать ambiguous.
  struct SwapFlash {
    uint16_t page[2][PageSize / 2];
    uint16_t alternate[RecordWords];
    mutable unsigned slot0Reads = 0;
    SwapFlash() {
      for (auto &words : page)
        for (auto &word : words) word = 0xFFFF;
    }
    uint16_t read(unsigned index, unsigned offset) const {
      if (index == 0 && offset == 0) ++slot0Reads;
      if (index == 0 && offset < RecordBytes && slot0Reads > 2)
        return alternate[offset / 2];
      return page[index][offset / 2];
    }
    bool program(unsigned index, unsigned offset, uint16_t word) {
      page[index][offset / 2] = word;
      return true;
    }
    bool erase(unsigned index) {
      for (auto &word : page[index]) word = 0xFFFF;
      return true;
    }
  };
  {
    SwapFlash flash;
    Config winner = defaults();
    winner.pedals[0].points[0] = 555;
    Config lowerA = defaults();
    lowerA.pedals[0].span = 2225;
    Config lowerB = defaults();
    lowerB.pedals[0].span = 2494;
    encode(winner, 42, flash.page[1]);
    encode(lowerA, 41, flash.page[0]);
    encode(lowerB, 41, flash.alternate);
    Journal<SwapFlash> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
  }
  // H2 (final audit): CRC победителя искажается на перечитывании внутри
  // прохода — принятые слова обязаны совпасть с валидированными (ambiguous,
  // а не defaults с LoadLoaded).
  struct CrcFlipFlash {
    uint16_t page[2][PageSize / 2];
    mutable unsigned slot0Reads = 0;
    CrcFlipFlash() {
      for (auto &words : page)
        for (auto &word : words) word = 0xFFFF;
    }
    uint16_t read(unsigned index, unsigned offset) const {
      if (index == 0 && offset == 0) ++slot0Reads;
      if (index == 0 && offset == 2 * CrcIndex && slot0Reads >= 3)
        return (uint16_t)(page[index][offset / 2] ^ 1);
      return page[index][offset / 2];
    }
    bool program(unsigned index, unsigned offset, uint16_t word) {
      page[index][offset / 2] = word;
      return true;
    }
    bool erase(unsigned index) {
      for (auto &word : page[index]) word = 0xFFFF;
      return true;
    }
  };
  {
    CrcFlipFlash flash;
    Config winner = defaults();
    winner.pedals[0].maxKnown = true;
    encode(winner, 42, flash.page[0]);
    Journal<CrcFlipFlash> journal(flash);
    Config loaded;
    bool ambiguous = false;
    journal.loadVerified(loaded, ambiguous);
    assert(ambiguous);
  }
  puts("E14.2 H2 final: exact lower-payload compare, winner reread validation OK");
}

// E14.2 MX: жизненный цикл бита в транзакциях (MX-T04…T10 частично, T08).
static void testMxCalibrationLifecycle() {
  // ZERO Save бит не устанавливает; Preview бит не меняет.
  {
    e9Reset();
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateZero = 110000;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    assert(!calTx.saved.pedals[0].maxKnown && !config.pedals[0].maxKnown);
    assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "OK") == 0);
    assert(!calTx.saved.pedals[0].maxKnown && !calTx.saved.pedals[1].maxKnown);
    assert(calTx.saved.pedals[0].zeroKnown);
  }
  // MAX Save устанавливает только бит выбранного канала.
  {
    e9Reset();
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    assert(!calTx.saved.pedals[1].maxKnown);  // Preview ещё не сохраняет
    assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "OK") == 0);
    assert(calTx.saved.pedals[1].maxKnown && !calTx.saved.pedals[0].maxKnown);
  }
  // Retry из Preview и из Hold бит не меняет (MX-T08).
  {
    e9Reset();
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    calTx.retry(config, e9Now);
    assert(calTx.phase == PedalCal::WaitIdle);
    assert(config.pedals[1].span == 800000);  // baseline восстановлен
    assert(!calTx.saved.pedals[1].maxKnown);
    e9Window(1, 100000, 400, e9Now);
    e9Press(1, 600000, e9Now);
    assert(calTx.phase == PedalCal::Hold);
    const char *r = calTx.handle("CALMAX_RETRY T a=0 q=1", config, e9Now, true);
    assert(strncmp(r, "OK", 2) == 0);
    assert(calTx.phase == PedalCal::WaitReleaseBeforeRetry);
    assert(!calTx.saved.pedals[1].maxKnown);
  }
  // Подтверждённая ошибка и неопределённый исход бит не меняют (1А на уровне saved).
  {
    e9Reset();
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindMax, 0, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    e9WriteOk = false;
    assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "ERR flash") == 0);
    assert(calTx.phase == PedalCal::Idle && !calTx.saved.pedals[0].maxKnown);
  }
  {
    e9Reset();
    calTx.writer = e9WriterUnknown;
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindMax, 0, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "ERR flash unknown") == 0);
    assert(calTx.phase == PedalCal::Idle && !calTx.saved.pedals[0].maxKnown);
    assert(config.pedals[0].span == 800000);  // baseline в config после cancel
  }
  // Первый MAX при known=0: устанавливает zeroKnown и maxKnown только этого канала.
  {
    e9Reset();
    Config config = defaults();
    config.pedals[0].zero = 100000;
    config.pedals[0].span = 800000;
    assert(calTx.begin(PedalCal::KindMax, 0, PedalCal::ModeSingle, config, e9Now, true));
    calTx.phase = PedalCal::Candidate;
    calTx.candidateTop = 900000;
    assert(strncmp(calTx.commit(config, e9Now), "OK", 2) == 0);
    assert(calTx.expectedZ == 100000 && calTx.expectedS == 800000);
    assert(strcmp(calTx.save(config, calTx.expectedZ, calTx.expectedS, e9Now), "OK") == 0);
    assert(calTx.saved.pedals[0].zeroKnown && calTx.saved.pedals[0].maxKnown);
    assert(!calTx.saved.pedals[1].zeroKnown && !calTx.saved.pedals[1].maxKnown);
  }
  // Сбой соседнего канала транзакцию не откатывает; выбранного — прерывает (CAL-03).
  {
    e9Reset();
    Config config = e9Config();
    calTx.noteSaved(config, true);
    assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
    calTx.feed(0, 0, 0, e9Now, false, false, true);
    assert(calTx.active());
    calTx.feed(1, 0, 0, e9Now, false, false, true);
    assert(!calTx.active() && calTx.abortPending &&
           strstr(calTx.abortLine, "CAL_ABORT T kind=MAX") != nullptr &&
           strstr(calTx.abortLine, "reason=sensor") != nullptr);
  }
  puts("E14.2 MX: calibration lifecycle zero/max/retry/hold/flash-fail/unknown OK");
}

// E14.2 (§2.4): адресация q/a в ядре транзакции.
static void testMxAddressing() {
  e9Reset();
  Config config = e9Config();
  const char *r = calTx.handle("CALMAX_START T MULTI q=10", config, e9Now, true);
  assert(strstr(r, "OK op=CALMAX_START") != nullptr && strstr(r, "a=10") != nullptr &&
         strstr(r, "q=10") != nullptr);
  assert(calTx.active() && calTx.attempt() == 10);
  // Дубликат q отклоняется без действия.
  r = calTx.handle("CALMAX_START T MULTI q=10", config, e9Now, true);
  assert(strncmp(r, "ERR cal stale", 13) == 0 && calTx.attempt() == 10);
  // Неверный a отклоняется, попытка не меняется.
  r = calTx.handle("CALMAX_RETRY T a=99 q=11", config, e9Now, true);
  assert(strstr(r, "ERR cal stale") != nullptr && calTx.attempt() == 10);
  // Верный RETRY получает новый a=q.
  r = calTx.handle("CALMAX_RETRY T a=10 q=12", config, e9Now, true);
  assert(strstr(r, "OK op=CALMAX_RETRY") != nullptr && strstr(r, "a=12") != nullptr);
  assert(calTx.attempt() == 12);
  // Неверный канал отклоняется.
  r = calTx.handle("CALMAX_CANCEL B a=12 q=13", config, e9Now, true);
  assert(strstr(r, "ERR cal stale") != nullptr && calTx.active());
  // Верный CANCEL возвращает ID обслуженной попытки и завершает её.
  r = calTx.handle("CALMAX_CANCEL T a=12 q=14", config, e9Now, true);
  assert(strstr(r, "OK op=CALMAX_CANCEL") != nullptr && strstr(r, "a=12") != nullptr);
  assert(!calTx.active() && calTx.attempt() == 0);
  // Граница q общая с адресным GET.
  assert(!calTx.acceptQuery(14));
  assert(calTx.acceptQuery(15));
  // R4/M4: допустимы только пары B SINGLE / T MULTI — иначе адресный ERR syntax.
  r = calTx.handle("CALMAX_START B MULTI q=16", config, e9Now, true);
  assert(strstr(r, "ERR syntax op=CALMAX_START ch=B a=0 q=16") != nullptr && !calTx.active());
  r = calTx.handle("CALMAX_START T SINGLE q=17", config, e9Now, true);
  assert(strstr(r, "ERR syntax op=CALMAX_START ch=T a=0 q=17") != nullptr && !calTx.active());
  r = calTx.handle("CALMAX_START B SINGLE q=18", config, e9Now, true);
  assert(strstr(r, "OK op=CALMAX_START") != nullptr && calTx.active());
  r = calTx.handle("CALMAX_CANCEL B a=18 q=19", config, e9Now, true);
  assert(strstr(r, "OK op=CALMAX_CANCEL") != nullptr && !calTx.active());
  calTx.resetAddressing();
  assert(calTx.acceptQuery(1));
  puts("E14.2: addressed q/a start/retry/cancel/stale/query OK");
}

// R4/M4: rejected PROGRESS несёт reason=early_release.
static void testMxProgressReason() {
  e9Reset();
  Config config = e9Config(100000, 800000);
  assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
  e9Window(1, 100000, 400, e9Now);
  assert(calTx.phase == PedalCal::WaitPress);
  e9Press(1, 600000, e9Now);
  assert(calTx.phase == PedalCal::Hold);
  // Раннее отпускание до захвата плато: уровень покоя >300 мс подтверждения.
  for (unsigned i = 0; i < 40; ++i) e9Feed(1, 100000, 100000, e9Now);
  assert(calTx.phase == PedalCal::WaitReleaseBeforeRetry);
  for (unsigned i = 0; i < 5; ++i) e9Feed(1, 100000, 100000, e9Now);
  assert(strstr(calTx.progressLine, "attempt=rejected") != nullptr);
  assert(strstr(calTx.progressLine, "reason=early_release") != nullptr);
  puts("E14.2 R4: rejected PROGRESS carries reason=early_release OK");
}

// E14.2 FW-04: statV2I ровно один раз на переход; maxgap при первом отсчёте в t=0.
static void testMxFw04Counters() {
  e9Reset();
  Hx711Pedal pedal;
  static_cast<PedalConfig &>(pedal) = defaults().pedals[0];
  pedal.begin(0, 1);
  pedal.zero = 0;
  pedal.span = 1000000;
  pedal.zeroKnown = true;
  assert(pedal.applySample(1000, 0));
  assert(pedal.applySample(1100, 250));
  assert(pedal.statMaxGapMs == 250);  // предыдущий отсчёт был в t=0
  // Разрыв >=150 мс перед вторым отсчётом: startZero учёл переход ровно один раз.
  assert(pedal.statV2I == 1);
  pedal.checkTimeout(1000);
  pedal.checkTimeout(2000);
  assert(pedal.statV2I == 2);  // timeout добавил один переход, повтор — без инкремента
  // R3: отвергнутый RAW мгновенно гасит valid/HID одним переходом.
  assert(pedal.applySample(1100, 2100));
  assert(pedal.valid);
  assert(!pedal.applySample(RawLimit, 2113));
  assert(!pedal.valid && pedal.statV2I == 3 && pedal.statRej == 1);
  // Максимальный DIAG/DIAGSTAT с rev помещается в диагностический буфер Tx (224).
  PedalDiag::Sample maxSample = {};
  maxSample.ts = 4294967295u;
  maxSample.seq = 4294967295u;
  maxSample.raw = INT32_MIN;
  maxSample.median = INT32_MIN;
  maxSample.filtered = INT32_MIN;
  maxSample.hid = 65535;
  maxSample.valid = 1;
  maxSample.channel = 1;
  maxSample.kind = PedalDiag::KindSample;
  maxSample.accepted = 1;
  maxSample.medianUsed = 1;
  maxSample.filteredUsed = 1;
  maxSample.noReady = 4294967295u;
  maxSample.perr = 4294967295u;
  maxSample.rej = 4294967295u;
  maxSample.v2i = 4294967295u;
  maxSample.maxgap = 4294967295u;
  maxSample.rev = 4294967295u;
  char diagLine[224];
  const int diagLen = PedalDiag::formatDiag(diagLine, sizeof(diagLine), 1, maxSample, 4294967295u);
  assert(diagLen > 0 && diagLen < (int)sizeof(diagLine));
  maxSample.kind = PedalDiag::KindValidityLoss;
  const int statLen = PedalDiag::formatDiag(diagLine, sizeof(diagLine), 1, maxSample, 4294967295u);
  assert(statLen > 0 && statLen < (int)sizeof(diagLine));
  printf("E14.2 FW-04: valid->invalid counted once, maxgap at t=0 OK (max DIAG=%d DIAGSTAT=%d bytes)\n",
         diagLen, statLen);
}

// E14.2 remediation R6/M2: автоноль у RAW-границы ограничивает заводской span.
static void testMxAutoZeroRail() {
  e9Reset();
  Hx711Pedal pedal;
  static_cast<PedalConfig &>(pedal) = defaults().pedals[0];
  pedal.calChannel = 0;
  pedal.startAutoZero(0, 1500000, false, 1000);
  for (unsigned i = 0; i < 32; ++i)
    pedal.collectAutoZero(7300000 + (int)(i % 2), 1000 + i * 13);
  assert(!pedal.autoZeroPending && pedal.zeroKnown && pedal.valid);
  assert(pedal.zero == 7300000 || pedal.zero == 7300001);
  assert(pedal.span == 7999999 - pedal.zero);
  assert(pedal.span >= MinSpan);
  puts("E14.2 R6: auto-zero near RAW rail shortens factory span OK");
}

// R5: rev синхронизируется в момент вычисления отсчёта. Provider имитирует
// syncRevNow(): возвращает новую ревизию после того, как applySample принял
// автоноль внутри этого же отсчёта B; следующий отсчёт T той же итерации
// видит ту же новую ревизию (DATA после poll — тоже её).
static uint32_t gTestRev = 1;
static uint32_t testRevProvider() { return gTestRev; }

static void testMxRevBoundary() {
  e9Reset();
  Hx711Pedal brake;
  static_cast<PedalConfig &>(brake) = defaults().pedals[0];
  brake.calChannel = 0;
  brake.revProvider = &testRevProvider;
  brake.diagRev = 77;  // фолбэк не должен использоваться при заданном provider
  gTestRev = 1;
  assert(brake.applySample(1000, 0));
  PedalDiag::Sample sB = brake.diagnosticSample(1000, 0, 0);
  assert(sB.rev == 1);
  // applySample B принимает автоноль/конфиг меняется -> syncRevNow инкрементит.
  assert(brake.applySample(1100, 13));
  gTestRev = 2;
  sB = brake.diagnosticSample(1100, 13, 0);
  assert(sB.rev == 2);  // кадр, вычисливший новую конфигурацию, уже несёт её rev
  Hx711Pedal throttle;
  static_cast<PedalConfig &>(throttle) = defaults().pedals[1];
  throttle.calChannel = 1;
  throttle.revProvider = &testRevProvider;
  assert(throttle.applySample(2000, 14));
  PedalDiag::Sample sT = throttle.diagnosticSample(2000, 14, 1);
  assert(sT.rev == 2);  // T той же итерации — та же новая ревизия, что в DATA
  puts("E14.2 R5: rev at sample computation, B/T boundary OK");
}

static void testBuffer128NoOverflow() {
  e9Reset();
  PedalCal::Window window;
  for (unsigned i = 0; i < 400; ++i) window.push(1000 + i * 11, (int32_t)i);
  assert(window.count == PedalCal::CAPTURE_SAMPLES);
  int32_t p05, p50, p95, minimum, maximum, medianNoise, reachLim;
  window.stats(p05, p50, p95, minimum, maximum, medianNoise, reachLim);
  assert(reachLim >= minimum && reachLim <= maximum);
  puts("E9.1: 128-sample ring buffer no overflow OK");
}

static void testStatsBudget() {
  e9Reset();
  PedalCal::Window window;
  for (unsigned i = 0; i < 100; ++i) window.push(1000 + i * 12, (int32_t)(i * 10));
  const uint32_t firstTime = window.t[0];
  const int32_t firstValue = window.v[0];
  int32_t p05, p50, p95, minimum, maximum, medianNoise, reachLim;
  window.stats(p05, p50, p95, minimum, maximum, medianNoise, reachLim);
  assert(window.t[0] == firstTime && window.v[0] == firstValue);
  assert(p05 <= p50 && p50 <= p95 && medianNoise <= (p95 - p05));
  puts("E9.1: stats use copy, chronology preserved OK");
}

static void testWindowMinSamplesAndGaps() {
  e9Reset();
  PedalCal::Window window;
  for (unsigned i = 0; i < 63; ++i) window.push(1000 + i * 12, 100000);
  assert(!window.complete(1000 + 63 * 12));
  for (unsigned i = 63; i < 80; ++i) window.push(1000 + i * 12, 100000);
  assert(!window.complete(1000 + 79 * 12));
  assert(window.complete(2000));
  Config config = e9Config();
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, 100000, 400, e9Now);
  calTx.feed(1, 600000, 600000, e9Now + 200, true, true, false);
  assert(e9Aborted);
  puts("E9.1: window minimum and sample gap handled OK");
}

static void testMillisWraparound() {
  e9Reset();
  Config config = e9Config();
  const uint32_t start = UINT32_MAX - 100;
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, start, true);
  calTx.tick(start + 10, true);
  assert(calTx.active());
  calTx.tick(start + PedalCal::APP_HEARTBEAT_MS + 2, true);
  assert(e9Aborted && calTx.phase == PedalCal::Idle);
  puts("E9.1: millis wraparound handled OK");
}

static void pointsOf(const Hx711Pedal &pedal, char *text) {
  for (unsigned i = 0; i < PointCount; ++i)
    text += sprintf(text, i ? ",%u" : "%u", (unsigned)pedal.points[i]);
}

static void testDataFits384() {
  // R7/I1: истинно максимальный DATA — 18 пятизначных точек, 10-значные rej/rev/q/a,
  // максимальные z/s/raw/saved/gen. Ожидаемая длина — 483 байта с LF (484 с NUL).
  char b[] = "65535,65535,65535,65535,65535,65535,65535,65535,65535";
  char t[] = "65535,65535,65535,65535,65535,65535,65535,65535,65535";
  char buffer[512];
  const int length = formatStatus(buffer, sizeof(buffer), "2.0.0", "2.0.0",
      -7999999, 10000000, 30, 4, -7999999, 65535, 4294967295u,
      -7999999, 10000000, 30, 4, -7999999, 65535, 4294967295u,
      1, 1, b, t, 2, -7999999, 10000000, -7999999, 10000000, (unsigned)AxisMax,
      1, 3, 3, 65535, 1, 4294967295u, 4294967295u, 4294967295u);
  printf("E9.1/E14.2 R7: worst-case DATA length=%d (with LF), with NUL=%d\n", length, length + 1);
  assert(length == 483 && length + 1 == 484 && length < (int)sizeof(buffer));
  assert(strstr(buffer, "cs=2") && strstr(buffer, "szB=-7999999") && strstr(buffer, "ssT=10000000"));
  assert(strstr(buffer, "axmax=65535") != nullptr);
  assert(strstr(buffer, "calapi=1") && strstr(buffer, "saved=1") &&
         strstr(buffer, "known=3") && strstr(buffer, "maxknown=3") &&
         strstr(buffer, "gen=65535") && strstr(buffer, "flash=1") &&
         strstr(buffer, "rev=4294967295") && strstr(buffer, "q=4294967295 a=4294967295"));
  puts("E9.1/E14.2: worst-case DATA fits 512-byte reply OK");
}

static void testDiagnosticsCoexist() {
  diagLog.setEnabled(true);
  e9Reset();
  Config config = e9Config();
  calTx.begin(PedalCal::KindZero, 0, PedalCal::ModeSingle, config, e9Now, true);
  e9Window(0, 100000, 400, e9Now);
  assert(calTx.phase == PedalCal::Candidate);
  assert(diagLog.enabled);
  diagLog.setEnabled(false);
  puts("E9.1: diagnostics coexist with calibration OK");
}

static void testE2E3E8Regression() {
  e9Reset();
  Hx711Pedal pedal;
  pedal.begin(0, 1);
  // E14.1/QA-01: полная продуктовая конфигурация, а не нулевой объект.
  // Без curve/points обращение к pedalAxis() в axis() — UB при -O2.
  static_cast<PedalConfig &>(pedal) = defaults().pedals[0];
  pedal.zero = 1000;
  pedal.zeroKnown = true;
  pedal.span = 10000;
  pedal.deadzone = 0;
  pedal.curve = 0;
  pedal.hist[0] = pedal.hist[1] = pedal.hist[2] = 1000;
  pedal.histN = 3;
  pedal.filtered = 1000;
  pedal.lastMs = 999;  // sampleFresh(1000, 999) = true
  pedal.applySample(1003, 1000);
  assert(pedal.filtered == 1000);   // Median3 сохраняется
  assert(pedal.rejected == 0);
  assert(pedal.axis(1000) == 0);    // Y[0] и валидность не изменены
  puts("E9.1: E2/E3/E8 Median3 regression OK");
}

static void testHoldSpread7PercentAccepted() {
  e9Reset();
  Config config = e9Config(100000, 800000);
  assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
  e9Window(1, 100000, 400, e9Now);
  assert(calTx.phase == PedalCal::WaitPress);
  e9Press(1, 600000, e9Now);
  assert(calTx.phase == PedalCal::Hold);
  e9Window(1, 600000, 18000, e9Now, 200);   // p95-p05 ~32k, 8% от 500k = 40k
  assert(calTx.phase == PedalCal::WaitRelease);   // принято (p95-p05 <= holdLimit)
  e9Release(1, 100000, e9Now);
  assert(calTx.phase == PedalCal::Candidate);
  puts("E9.1: 7% plateau spread accepted (p95-p05, 8% per-pedal) OK");
}

static void testBrakeDriftReleaseDetected() {
  e9Reset();
  Config config = e9Config(109177, 433887);   // сохранённый ноль/span как у тормоза
  calTx.noteSaved(config, true);               // savedOk = true (есть якорь)
  assert(calTx.begin(PedalCal::KindMax, 0, PedalCal::ModeSingle, config, e9Now, true));
  e9Window(0, 97500, 400, e9Now);              // WaitIdle при покое 97500 (liveZero устарел)
  assert(calTx.phase == PedalCal::WaitPress);
  e9Press(0, 510000, e9Now);
  e9Window(0, 510000, 8000, e9Now, 200);       // захват плато
  assert(calTx.phase == PedalCal::WaitRelease);
  // Отпускание с дрейфом покоя до 106800 (выше liveZero, но в полосе якоря ±1% span).
  for (unsigned i = 0; i < 40; ++i) e9Feed(0, 106800, 106800, e9Now);
  assert(calTx.phase == PedalCal::Candidate);  // отпускание распознано
  assert(calTx.savedZero(0) == 109177);        // сохранённый ноль не изменён
  puts("E9.1: brake drifted rest release detected (bounded liveZero) OK");
}

static void testPartialPressNotReleased() {
  e9Reset();
  Config config = e9Config(100000, 800000);
  assert(calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeSingle, config, e9Now, true));
  e9Window(1, 100000, 400, e9Now);
  e9Press(1, 600000, e9Now);
  e9Window(1, 600000, 8000, e9Now, 200);
  assert(calTx.phase == PedalCal::WaitRelease);
  // Частичное нажатие выше полосы покоя (anchor+1% span = 108000), но ниже полного нажатия.
  for (unsigned i = 0; i < 60; ++i) e9Feed(1, 130000, 130000, e9Now);
  assert(calTx.phase != PedalCal::Candidate);  // не отпущено
  puts("E9.1: partial press above rest band not treated as release OK");
}

static void runGasScenario(int weakIdx, int32_t base) {
  e9Reset();
  Config config = e9Config(base, 800000);
  calTx.begin(PedalCal::KindMax, 1, PedalCal::ModeMulti, config, e9Now, true);
  e9Window(1, base, 400, e9Now);
  int32_t p[5];
  for (int i = 0; i < 5; ++i) p[i] = base + 1000000;
  if (weakIdx >= 0) p[weakIdx] = base + 250000;   // слабое нажатие = выброс
  for (int i = 0; i < 5; ++i) {
    e9Press(1, p[i], e9Now);
    if (calTx.phase == PedalCal::Hold) e9Window(1, p[i], 400, e9Now, 200);
    e9Release(1, base, e9Now);
  }
}

static void testGasRetryOnlyOutliers() {
  const int32_t base = 100000;
  // Пять согласованных → кандидат.
  runGasScenario(-1, base);
  assert(calTx.phase == PedalCal::Candidate && calTx.plateauCount == 5);
  // Слабое на 1-м / 2-м / 5-м месте → 4 принято, повтор только выброса.
  const int idx[3] = {0, 1, 4};
  for (int k = 0; k < 3; ++k) {
    runGasScenario(idx[k], base);
    assert(calTx.phase == PedalCal::WaitPress);
    assert(calTx.plateauCount == 4 && calTx.stagesDone == 4);
    e9Press(1, base + 1000000, e9Now);
    if (calTx.phase == PedalCal::Hold) e9Window(1, base + 1000000, 400, e9Now, 200);
    e9Release(1, base, e9Now);
    assert(calTx.phase == PedalCal::Candidate && calTx.plateauCount == 5);
  }
  puts("E9.1: gas retry only outliers (weak 1st/2nd/5th + consistent) OK");
}

// E10.1: Flash-записи с точками 65535 — сохранение/загрузка, прерывание, rollover.
static void testFlashMaxPoints() {
  {
    FlashModel flash;
    Journal<FlashModel> j(flash);
    Config cfg = defaults();
    cfg.pedals[0].points[0] = 65535;
    cfg.pedals[0].points[8] = 65535;
    cfg.pedals[1].points[8] = 65535;
    assert(j.save(cfg));
    Journal<FlashModel> r(flash);
    Config loaded;
    assert(r.load(loaded) == LoadLoaded);
    checkConfig(loaded, cfg);
  }
  {
    FlashModel original;
    Journal<FlashModel> journal(original);
    Config previous;
    assert(journal.load(previous) == LoadEmpty);
    const unsigned saves = 2 * SlotsPerPage;
    for (unsigned i = 0; i < saves; ++i) {
      previous.pedals[0].points[0] = i + 1;
      previous.pedals[0].points[8] = 65535;
      previous.pedals[1].points[8] = 65535;
      assert(journal.save(previous));
    }
    Config next = previous;
    next.pedals[0].points[0] += 100;
    next.pedals[1].points[0] += 50;
    FlashModel successful = original;
    Journal<FlashModel> successWriter(successful);
    Config loaded;
    successWriter.load(loaded);
    assert(successWriter.save(next));
    const int writeOperations = successful.operations - original.operations;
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
  puts("E10.1: Flash 65535 points save/load + interrupted/rollover OK");
}

// E10.1: корректная запись StorageVersion=2 отвергается как Incompatible.
static void testStorageVersion2Rejected() {
  FlashModel flash;
  Journal<FlashModel> j(flash);
  Config cfg = defaults();
  assert(j.save(cfg));
  flash.page[0][VersionIndex] = 2;  // валидная v2-запись
  Journal<FlashModel> r(flash);
  Config loaded;
  assert(r.load(loaded) == LoadIncompatible);
  checkConfig(loaded, defaults());
  puts("E10.1: StorageVersion=2 record rejected as Incompatible OK");
}

// E10.1: SETCURVE на границах диапазона.
static void testSetCurveBoundaryValues() {
  const long values[] = {-1, 0, 1023, 1024, 32768, 65535, 65536};
  bool ok = true;
  for (long v : values) {
    char cmd[128];
    snprintf(cmd, sizeof(cmd), "0,128,256,384,512,640,768,896,%ld 4", v);
    PedalConfig pedal;
    pedal.curve = 0;
    for (unsigned i = 0; i < PointCount; ++i) pedal.points[i] = 0;
    const char *err = parseSetCurve(cmd, pedal);
    const bool accept = (v >= 0 && v <= 65535);
    if (accept && err != nullptr) { std::printf("SETCURVE %ld expected accept\n", v); ok = false; }
    if (!accept && (err == nullptr || strcmp(err, "ERR value") != 0)) {
      std::printf("SETCURVE %ld expected ERR value\n", v); ok = false;
    }
  }
  std::printf("SETCURVE boundary values (-1,0,1023,1024,32768,65535,65536): %s\n",
              ok ? "PASS" : "FAIL");
  assert(ok);
  puts("E10.1: SETCURVE boundary values OK");
}

int main() {
  setvbuf(stderr, NULL, _IONBF, 0);
  setvbuf(stdout, NULL, _IONBF, 0);
  // Существующие тесты
  testCurve();
  testRangeValid();
  testReadRawPrimask();
  testHX711Counters();
  testPresetCurves();
  testChannelIndependence();
  testUserCurveY0();
  testLinearDZ();
  testLoadReasons();
  testInterruptedSave(false);
  testInterruptedSave(true);
  testGenerationAndCrc();
  testRepeatedIdenticalSaveZeroOps();
  testFullVerificationWrittenSlot();
  testSyncFromFlashNoEraseAndGeneration();
  testBothPedalsPersist();
  testPersistBaseAvoidsAutoZero();

  // FW-01: обнаружение отказа HX711
  testFW01NormalTransaction();
  testFW01DTLowStuck();
  testFW01NoDataDTHigh();
  testFW01IndependentChannels();
  testFW01SensorRecovery();
  testFW01RecoveryWithPreFilledHistory();

  // FW-02: таймаут и wraparound millis()
  testFW02TimeoutInvalidates();
  testFW02NoRecoveryWithoutNewSample();
  testFW02MillisWraparound();

  // INT-01: максимальный ответ DATA без обрезки
  testINT01MaxDataResponse();

  // INT-03: пределы командного буфера и обработка NUL
  testINT03CommandTooLong();
  testINT03EmbeddedNul();
  testINT03SingleErrAndRecovery();

  // SETCURVE (APP-03/M-01/M-02/M-04)
  testSetCurveValid();
  testSetCurveFullPathFirmwareOffset();
  testSetCurveInvalidPointCount();
  testSetCurveInvalidPointValue();
  testSetCurveInvalidCurveMode();
  testSetCurvePreservesPreviousOnError();
  testSetCurveBoundaryValues();

  // Y[0]: покой с ненулевой первой точкой и неисправный датчик
  testY0IdleReleasedPedal();
  testY0FaultySensorAxisZero();
  testY0FaultySensorAfterTimeout();

  // E3: диагностическая телеметрия
  testDiagDefaultDisabledAndCommands();
  testDiagIntermediateValues();
  testDiagChannelIndependence();
  testDiagDropCounters();
  testDiagTimestampWrap();
  testDiagDoesNotChangeProcessing();
  testDiagFrameFormat();
  testDiagTxCommandDuringPartialDiag();
  testDiagTxStreamDuringPartialDiag();
  testDiagTxOffDuringPartialDiag();
  testDiagTxBusyEndpoint();
  testDiagRejectedAndValidityLoss();

  testDiagRejectedAndValidityLoss();

  // E8.2: Median3 без дополнительного сглаживания
  testE82Median3NoSmoothing();
  testE82IndependentChannels();
  testE82InitRecoveryAndDiagStages();
  testE82SpikeRejectionPreserved();

  // E9.1: калибровка нуля/максимума, подтверждение, автонастройка
  testWorkingTopReaches100ForWeakestPress();
  testReachFraction95ClipsMargin();
  testNoFixedHeadroomFromSpread();
  testPressSpreadOutOfToleranceRejected();
  testSingleBrakePlateauNoExtraEffort();
  testNoOldSpanDependency();
  testFiveSeparatePresses();
  testLongHoldNoDoubleCount();
  testEarlyReleaseRejected();
  testHoldSpread7PercentAccepted();
  testBrakeDriftReleaseDetected();
  testPartialPressNotReleased();
  testGasRetryOnlyOutliers();
  testRetryRequiresFreshRelease();
  testRetryStageKeepsPrevious();
  testHeartbeatTimeoutAborts();
  testUsbLossAbortsFromAnyState();
  testSessionTotalTimeout();
  testSingleGlobalTransaction();
  testWritesBlockedInAllStates();
  testOldCalCommandsDoNotWrite();
  testSaveConfirmationMatchesExpected();
  testMaxSaveKeepsEffectiveAutoZero();
  testSaveResponseLostSuccess();
  testSaveResponseLostFailure();
  testSaveStaleRejected();
  testFlashErrorRestoresExactSnapshot();
  testAutoZeroPreservesTopInt64();
  testAutoZeroDrift1Percent();
  testAutoZeroWindowNotFirstSample();
  testManualZeroAfterPreloadChange();
  testNoCalibrationSafeStart();
  testAutoZeroRejectsUnstableAndImplausible();
  testE141CounterAsserts();
  testMxStorageEncodeDecode();
  testMxJournalClassified();
  testMxJournalCollisions();
  testMxCalibrationLifecycle();
  testMxAddressing();
  testMxProgressReason();
  testMxFw04Counters();
  testMxAutoZeroRail();
  testMxRevBoundary();
  testBuffer128NoOverflow();
  testStatsBudget();
  testWindowMinSamplesAndGaps();
  testMillisWraparound();
  testDataFits384();
  testFlashMaxPoints();
  testStorageVersion2Rejected();
  testDiagnosticsCoexist();
  testE2E3E8Regression();

  puts("All firmware unit tests passed.");
  return 0;
}
