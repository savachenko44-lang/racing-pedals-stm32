#pragma once

#include "pedal_curve.h"
#include "pedal_calibration.h"
#include "pedal_diag.h"
#include "pedal_storage.h"

#include <algorithm>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#if defined(__STM32F1__)
// E9.6: CMSIS PRIMASK без core_cm3.h (inline asm, только прошивка).
// "memory" clobber: запрещает переупорядочивание доступа к памяти.
static inline uint32_t __get_PRIMASK() { uint32_t r; __asm volatile("mrs %0, primask" : "=r"(r) : : "memory"); return r; }
static inline void __set_PRIMASK(uint32_t v) { __asm volatile("msr primask, %0" :: "r"(v) : "memory"); }
static inline void __disable_irq() { __asm volatile("cpsid i" ::: "memory"); }
#endif

using namespace PedalStorage;

constexpr uint8_t ZERO_SAMPLES = 32;

struct Hx711Pedal;

// ============================================================
//  Один канал HX711
// ============================================================
struct Hx711Pedal : PedalConfig {
  uint8_t  dtPin    = 0;
  uint8_t  sckPin   = 0;
  int32_t  filtered = 0;
  uint32_t lastMs   = 0;
  bool     hasLastSample = false;  // E14.2 FW-04: t=0 — допустимый момент отсчёта
  bool     valid    = false;
  bool     protocolError = false;  // FW-01: нарушение протокола HX711

  // Режим фильтрации канала. E8.2: Median3 без дополнительного сглаживания
  // для обоих каналов. SAEMA (alpha_min=0.35, alpha_max=1.0, k=800) —
  // задокументированный резервный вариант; переключатели в пользовательском
  // приложении не добавляются. Поле сохранено для независимого выбора
  // алгоритмов газа и тормоза в будущем.
  enum FilterMode : uint8_t {
    FilterMedian3 = 0,
    FilterSaemaReserve = 1  // резерв, не реализован в E8.2
  };
  uint8_t  filterMode = FilterMedian3;

  int32_t  hist[3]  = {0, 0, 0};   // последние 3 сырых отсчёта
  uint8_t  histN    = 0;
  uint32_t rejected = 0;           // сколько отсчётов забраковано
  // E9.6: диагностические счётчики (вывод только в DIAGSTAT).
  uint32_t statNoReady = 0;        // readRaw=false без protocol error (нет готовности DOUT)
  uint32_t statProtoErr = 0;       // нарушение протокола HX711
  uint32_t statRej = 0;            // отбракованные отсчёты (±RawLimit)
  uint32_t statV2I = 0;            // переходы valid 1->0
  uint32_t statMaxGapMs = 0;       // макс. интервал между принятыми отсчётами

  // E3: след обработки конкретного отсчёта для диагностики. Заполняется
  // внутри applySample() в тех же точках, где алгоритм использует значение.
  PedalDiag::ProcessingTrace diagTrace;

  int32_t zeroSamples[ZERO_SAMPLES];
  uint8_t zeroCount = 0;

  // E9.1: стартовый автоноль по полному окну из 32 отсчётов.
  // Решение принимается один раз; во время езды перекалибровки нет.
  uint8_t calChannel = 0;
  uint32_t diagRev = 0;      // E14.2: фолбэк, если revProvider не задан (хост-тесты)
  uint32_t (*revProvider)() = nullptr;  // R5: синхронизация rev в момент вычисления кадра   // 0 = тормоз, 1 = газ
  bool autoZeroPending = false;
  bool autoZeroHasSaved = false;
  int32_t autoZeroSavedZero = 0;
  int32_t autoZeroSavedSpan = 0;
  int32_t autoZeroSamples[ZERO_SAMPLES];
  uint8_t autoZeroCount = 0;
  uint8_t autoZeroBad = 0;
  uint32_t autoZeroStartMs = 0;

  void begin(uint8_t dt, uint8_t sck) {
    dtPin  = dt;
    sckPin = sck;

    pinMode(dtPin, INPUT);  // E9.5: DT без внутренней подтяжки (push-pull HX711)
    pinMode(sckPin, OUTPUT);
    digitalWrite(sckPin, LOW);     // HIGH дольше 60 мкс усыпляет HX711
  }

  bool ready() const { return digitalRead(dtPin) == LOW; }

  bool readRaw(int32_t &out) {
    if (!ready()) return false;

    // E9.6: критическая секция — 24 бита + 25-й импульс. Прерывания
    // запрещаются только здесь (не во время ожидания готовности DOUT).
    // PRIMASK сохраняется и восстанавливается на всех путях выхода.
    const uint32_t primask = __get_PRIMASK();
    __disable_irq();
    uint32_t bits = 0;
    for (uint8_t i = 0; i < 24; ++i) {
      digitalWrite(sckPin, HIGH);
      delayMicroseconds(1);
      bits = (bits << 1) | (digitalRead(dtPin) ? 1u : 0u);
      digitalWrite(sckPin, LOW);
      delayMicroseconds(1);
    }
    // 25th pulse for channel A gain 128; DT should transition to HIGH after it.
    digitalWrite(sckPin, HIGH);
    delayMicroseconds(1);
    const bool dtAfter25th = digitalRead(dtPin) == HIGH;
    digitalWrite(sckPin, LOW);
    __set_PRIMASK(primask);

    if (!dtAfter25th) {
      protocolError = true;
      return false;
    }

    int32_t v = static_cast<int32_t>(bits);
    if (v & 0x800000) v -= 0x1000000;
    out = v;
    return true;
  }

  static int32_t median3(int32_t a, int32_t b, int32_t c) {
    if ((a <= b && b <= c) || (c <= b && b <= a)) return b;
    if ((b <= a && a <= c) || (c <= a && a <= b)) return a;
    return c;
  }

  // E14.2 FW-04: единый учёт перехода valid 1->0 — ровно один инкремент
  // statV2I на переход, без повторных инкрементов при устойчивом отказе.
  void noteInvalidTransition() {
    if (valid) {
      valid = false;
      ++statV2I;
    }
  }

  void startZero() {
    zeroCount = histN = 0;
    noteInvalidTransition();
  }

  // E9.1: автоноль запускается один раз после загрузки конфигурации.
  // При cs=0 aucun сохранённый ноль неприменим; HID остаётся нулевым,
  // пока не принято устойчивое окно (valid=false).
  void startAutoZero(int32_t savedZero, int32_t savedSpan, bool hasSaved, uint32_t now) {
    autoZeroPending = true;
    autoZeroHasSaved = hasSaved;
    autoZeroSavedZero = savedZero;
    autoZeroSavedSpan = savedSpan;
    autoZeroCount = autoZeroBad = 0;
    autoZeroStartMs = now;
    zeroCount = histN = 0;
    noteInvalidTransition();
    filtered = 0;
  }

  void autoZeroInvalid() { autoZeroBad = 1; }

  void collectAutoZero(int32_t raw, uint32_t now) {
    if (autoZeroBad || (autoZeroCount && now - autoZeroStartMs > SampleTimeoutMs)) {
      autoZeroCount = autoZeroBad = 0;
      autoZeroStartMs = now;
    }
    if (autoZeroCount == 0) autoZeroStartMs = now;
    uint8_t i = autoZeroCount++;
    while (i > 0 && autoZeroSamples[i - 1] > raw) {
      autoZeroSamples[i] = autoZeroSamples[i - 1];
      --i;
    }
    autoZeroSamples[i] = raw;
    autoZeroStartMs = now;
    if (autoZeroCount < ZERO_SAMPLES) return;

    int32_t copy[ZERO_SAMPLES];
    for (uint8_t k = 0; k < ZERO_SAMPLES; ++k) copy[k] = autoZeroSamples[k];
    const int32_t p05 = copy[(ZERO_SAMPLES * 5) / 100];
    const int32_t p50 = copy[ZERO_SAMPLES / 2];
    const int32_t p95 = copy[(ZERO_SAMPLES * 95) / 100];
    const int32_t noiseRange = p95 - p05;
    int32_t dev[ZERO_SAMPLES];
    for (uint8_t k = 0; k < ZERO_SAMPLES; ++k) {
      const int32_t d = copy[k] - p50;
      dev[k] = d < 0 ? -d : d;
    }
    std::nth_element(dev, dev + ZERO_SAMPLES / 2, dev + ZERO_SAMPLES);
    const int32_t medianNoise = dev[ZERO_SAMPLES / 2];
    const int32_t range = copy[ZERO_SAMPLES - 1] - copy[0];
    const bool stable =
        noiseRange <= PedalCal::AUTO_ABS_RANGE &&
        medianNoise <= PedalCal::AUTO_ABS_RANGE / PedalCal::AUTO_NOISE_K &&
        range <= 4 * PedalCal::AUTO_ABS_RANGE;
    if (!stable) {
      autoZeroCount = 0;   // cs=0: повтор сбора; cs=1: тоже остаётся старый ноль
      if (autoZeroHasSaved) restoreAutoZeroSaved();
      return;
    }

    const int64_t top = (int64_t)autoZeroSavedZero + autoZeroSavedSpan;
    if (autoZeroHasSaved) {
      int64_t drift = (int64_t)p50 - autoZeroSavedZero;
      if (drift < 0) drift = -drift;
      // 1% от сохранённого span — правдоподобие, НЕ доказательство нагрузки.
      const int64_t limit = ((int64_t)autoZeroSavedSpan * PedalCal::AUTO_DRIFT_NUM) /
                            PedalCal::AUTO_DRIFT_DEN;
      if (drift > limit || top > PedalStorage::RawLimit || top < -PedalStorage::RawLimit) {
        restoreAutoZeroSaved();
        return;
      }
      const int64_t newSpan = top - p50;
      if (newSpan < PedalStorage::MinSpan || newSpan > PedalStorage::MaxSpan) {
        restoreAutoZeroSaved();
        return;
      }
      zero = p50;
      span = (int32_t)newSpan;
    } else {
      // cs=0: временный ноль. Ширина — подтверждённый saved-span ожидания
      // (при boot равен span загруженной базы; E14.2: мог измениться успешным
      // SET, пока сбор продолжается, — §2.6.3/2В). R6 (§2.2 п.1): заводской
      // span ограничивается доступным верхом 7 999 999 − zero; если остаток
      // меньше MinSpan — окно отклоняется и сбор повторяется.
      int64_t newSpan = (int64_t)autoZeroSavedSpan;
      const int64_t maxSpanAtZero = (PedalStorage::RawLimit - 1) - (int64_t)p50;
      if (newSpan > maxSpanAtZero) newSpan = maxSpanAtZero;
      if (newSpan < PedalStorage::MinSpan || newSpan > PedalStorage::MaxSpan) {
        autoZeroCount = 0;
        return;
      }
      zero = p50;
      span = (int32_t)newSpan;
    }
    autoZeroPending = false;
    zeroKnown = true;
    valid = true;
    filtered = zero;
    hist[0] = hist[1] = hist[2] = zero;
    histN = 3;
  }

  void restoreAutoZeroSaved() {
    const int64_t top = (int64_t)autoZeroSavedZero + autoZeroSavedSpan;
    const int64_t newSpan = top - autoZeroSavedZero;
    autoZeroPending = false;
    zero = autoZeroSavedZero;
    span = (newSpan >= PedalStorage::MinSpan && newSpan <= PedalStorage::MaxSpan)
           ? (int32_t)newSpan : autoZeroSavedSpan;
    zeroKnown = true;
    noteInvalidTransition();
    histN = 0;
    filtered = 0;
  }

  void collectZero(int32_t raw) {
    uint8_t i = zeroCount++;
    while (i > 0 && zeroSamples[i - 1] > raw) {
      zeroSamples[i] = zeroSamples[i - 1];
      --i;
    }
    zeroSamples[i] = raw;
    if (zeroCount == ZERO_SAMPLES) {
      zero = filtered = zeroSamples[ZERO_SAMPLES / 2];
      zeroKnown = true;
      valid = true;
      hist[0] = hist[1] = hist[2] = zero;
      histN = 3;
    }
  }


  // Выполняется в poll() независимо от наличия нового отсчёта.
  void checkTimeout(uint32_t now) {
    if (valid && !sampleFresh(now, lastMs)) {
      noteInvalidTransition();   // E9.6/E14.2 FW-04: переход valid 1->0 ровно один раз
      // Сброс устаревшей истории фильтра при таймауте.
      histN = 0;
      filtered = 0;
    }
  }

  // Обработка принятого отсчёта. Вызывается только из poll() после успешного readRaw().
  // Не вызывает Arduino-функции напрямую.
  // Возвращает true, если отсчёт принят и канал считается валидным.
  bool applySample(int32_t raw, uint32_t now) {
    // E3: след обработки. Пока не доказано обратное, этапы медианы и
    // фильтрации для этого отсчёта не выполнялись.
    diagTrace = PedalDiag::ProcessingTrace();
    diagTrace.median = raw;
    diagTrace.filtered = filtered;

    // E9.1: калибровочный контур читает вращение реального пути. Он не
    // меняет filtered/hist/rejected и не ослабляет Median3.
    const bool freshBefore = sampleFresh(now, lastMs);

    // Отбракованный отсчёт не восстанавливает валидность.
    if (raw <= -RawLimit || raw >= RawLimit) {
      ++rejected;
      ++statRej;   // E9.6
      noteInvalidTransition();  // R3: негодный RAW немедленно гасит HID, как LOW/timeout
      if (autoZeroPending) autoZeroInvalid();
      PedalCal::calTx.feed(calChannel, raw, filtered, now, false, false, false);
      return false;
    }

    if (!freshBefore) {
      startZero();
      if (autoZeroPending) autoZeroInvalid();
    }
    if (hasLastSample) {                // E14.2 FW-04: предыдущий отсчёт мог быть в t=0
      const uint32_t gap = now - lastMs;
      if (gap > statMaxGapMs) statMaxGapMs = gap;
    }
    lastMs = now;
    hasLastSample = true;
    if (autoZeroPending) {
      collectAutoZero(raw, now);
      const bool accepted = autoZeroPending || valid;
      diagTrace.accepted = accepted;
      diagTrace.filtered = filtered;
      PedalCal::calTx.feed(calChannel, raw, filtered, now, accepted, valid, false);
      return accepted;
    }
    if (!zeroKnown) {
      collectZero(raw);
      diagTrace.accepted = true;
      diagTrace.filtered = filtered;
      PedalCal::calTx.feed(calChannel, raw, filtered, now, true, valid, false);
      return true;
    }


    valid = true;

    hist[0] = hist[1];
    hist[1] = hist[2];
    hist[2] = raw;

    if (histN < 3) {
      ++histN;
      filtered = raw;
      diagTrace.accepted = true;
      diagTrace.filtered = filtered;
      PedalCal::calTx.feed(calChannel, raw, filtered, now, true, true, false);
      return true;
    }

    const int32_t med = median3(hist[0], hist[1], hist[2]);
    const int32_t dev = (raw > med) ? (raw - med) : (med - raw);
    // C-02: счётчик rejected остаётся ТОЛЬКО диагностическим. Он не влияет
    // ни на приём отсчёта, ни на попадание в буфер калибровки.
    if (dev > span / 2) ++rejected;

    // E8.2: Median3 без дополнительного сглаживания. Для валидных принятых
    // измерений после инициализации Filtered совпадает с Median. SAEMA
    // (alpha_min=0.35, alpha_max=1.0, k=800) оставлен как задокументированный
    // резервный вариант; переключатели в пользовательском приложении не
    // добавляются. Архитектура сохраняет независимость каналов для будущего
    // выбора алгоритмов.
    (void)filterMode;  // зарезервировано для независимого выбора алгоритмов
    filtered = med;

    diagTrace.accepted = true;
    diagTrace.median = med;          // медиана, реально использованная алгоритмом
    diagTrace.medianUsed = true;
    diagTrace.filtered = filtered;
    diagTrace.filteredUsed = true;
    PedalCal::calTx.feed(calChannel, raw, filtered, now, true, true, false);
    return true;
  }

  bool poll(uint8_t diagChannel = PedalDiag::ChannelBrake) {
    const uint32_t now = millis();
    const bool wasValid = valid;
    // Проверка таймаута выполняется независимо от наличия нового отсчёта.
    checkTimeout(now);

    int32_t raw;
    if (!readRaw(raw)) {
      if (protocolError) {
        ++statProtoErr;   // E9.6
        noteInvalidTransition();  // FW-01/FW-04: канал невалиден, переход учтён один раз
        protocolError = false;
        if (autoZeroPending) autoZeroInvalid();
        PedalCal::calTx.feed(calChannel, 0, 0, now, false, false, true);
        // Сброс устаревшей истории фильтра при ошибке протокола (как при таймауте).
        histN = 0;
        filtered = 0;
      } else {
        ++statNoReady;   // E9.6: нет готовности DOUT (не аппаратная ошибка)
      }
      // E3: потеря валидности без измерения. Фиктивный RAW не создаётся.
      if (diagLog.enabled && wasValid && !valid)
        diagLog.pushValidityLoss(diagChannel, validityLossSample(now, diagChannel));
      return false;
    }
    protocolError = false;
    // Применяем отсчёт только если канал ещё считается свежим (checkTimeout
    // мог сбросить valid, но applySample проверяет это явно ниже).
    applySample(raw, now);
    // E3: диагностика только читает состояние канала. Значение raw сохранено
    // до вызова applySample, поэтому в запись попадает исходный код HX711.
    if (diagLog.enabled)
      diagLog.push(diagChannel, diagnosticSample(raw, now, diagChannel));
    return true;
  }

  bool alive(uint32_t now) const {
    return valid && sampleFresh(now, lastMs);
  }

  // E14.2 (§2.3): свежесть сигнала для сторожевого прерывания калибровки —
  // принятый отсчёт не старше SAMPLE_GAP_MS, даже если valid ещё не выставлен
  // (окно сбора нуля). Отсутствие готовности <150 мс ошибкой не является.
  bool signalFresh(uint32_t now) const {
    return hasLastSample && sampleFresh(now, lastMs);
  }

  uint16_t axis(uint32_t now) const {
    return alive(now) ? pedalAxis(*this, filtered, calChannel) : 0;
  }

  // E3: снимок промежуточных значений после обработки отсчёта.
  // Читает состояние, но не изменяет фильтр, историю, валидность и HID.
  // med/fil и флаги этапов берутся из следа applySample(), а не вычисляются
  // повторно: поле med — значение, реально использованное алгоритмом.
  PedalDiag::Sample diagnosticSample(int32_t raw, uint32_t now, uint8_t channel) const {
    PedalDiag::Sample s;
    s.ts = now;
    s.seq = 0;               // присваивается журналом в момент записи
    s.raw = raw;             // до медианы и адаптивного фильтра
    s.median = diagTrace.median;
    s.filtered = diagTrace.filtered;
    const bool fresh = alive(now);
    s.hid = fresh ? pedalAxis(*this, filtered, calChannel) : 0;  // расчётное значение оси
    s.valid = fresh ? 1 : 0;
    s.channel = channel;
    s.kind = PedalDiag::KindSample;
    s.accepted = diagTrace.accepted ? 1 : 0;
    s.medianUsed = diagTrace.medianUsed ? 1 : 0;
    s.filteredUsed = diagTrace.filteredUsed ? 1 : 0;
    s.noReady = statNoReady; s.perr = statProtoErr; s.rej = statRej;
    s.v2i = statV2I; s.maxgap = statMaxGapMs;
    s.rev = revProvider ? revProvider() : diagRev;
    return s;
  }

  // E3: запись о потере валидности без нового отсчёта (таймаут/ошибка DT).
  PedalDiag::Sample validityLossSample(uint32_t now, uint8_t channel) const {
    PedalDiag::Sample s;
    s.ts = now;
    s.seq = 0;
    s.raw = 0;
    s.median = 0;
    s.filtered = 0;
    s.hid = 0;
    s.valid = 0;
    s.channel = channel;
    s.kind = PedalDiag::KindValidityLoss;
    s.accepted = 0;
    s.medianUsed = 0;
    s.filteredUsed = 0;
    s.noReady = statNoReady; s.perr = statProtoErr; s.rej = statRej;
    s.v2i = statV2I; s.maxgap = statMaxGapMs;
    s.rev = revProvider ? revProvider() : diagRev;
    return s;
  }
};
