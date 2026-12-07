#pragma once

// E9.1: временная калибровка в RAM. Единственная транзакция на контроллер.
// Заголовок не зависит от Arduino: все времена приходят из millis() снаружи.
// Media/Flash-запись выполняется через writer, чтобы сквозной путь был
// проверяем в C++-тестах без реальной прошивки.

#include "pedal_storage.h"

#include <algorithm>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

namespace PedalCal {
using namespace PedalStorage;

constexpr uint8_t CAPTURE_SAMPLES = 128;
constexpr uint8_t ZERO_WINDOW_SAMPLES = 32;
constexpr uint32_t WINDOW_MS = 1000;
constexpr uint8_t MIN_WINDOW_SAMPLES = 64;
constexpr uint32_t SAMPLE_GAP_MS = 150;

constexpr int32_t MIN_PRESS_RAW = 5000;
constexpr int32_t MIN_RELEASE_RAW = 2500;
constexpr int32_t ZERO_ABS_RANGE = 2000;
constexpr int32_t AUTO_ABS_RANGE = 5000;
constexpr uint8_t PRESS_NOISE_K = 8;
constexpr uint8_t RELEASE_NOISE_K = 4;
constexpr uint8_t ZERO_NOISE_K = 4;
constexpr uint8_t HOLD_NOISE_K = 4;
constexpr uint8_t AUTO_NOISE_K = 4;
constexpr uint32_t PRESS_CONFIRM_MS = 150;
constexpr uint32_t RELEASE_CONFIRM_MS = 300;
constexpr uint32_t MIN_HOLD_MS_BRAKE = 2500;
constexpr uint32_t MIN_HOLD_MS_THROTTLE = 2000;
constexpr uint32_t MAX_HOLD_MS_BRAKE = 5000;
constexpr uint32_t MAX_HOLD_MS_THROTTLE = 4000;
constexpr uint32_t RELEASE_TIMEOUT_MS = 5000;
constexpr uint32_t APP_HEARTBEAT_MS = 3000;
constexpr uint32_t SESSION_LIMIT_MS_BRAKE = 60000;
constexpr uint32_t SESSION_LIMIT_MS_THROTTLE = 180000;

constexpr int32_t HOLD_RANGE_FRAC_NUM_BRAKE = 8;  // 8% амплитуды (лог тормоза: разброс ~7.8%)
constexpr int32_t HOLD_RANGE_FRAC_NUM_GAS   = 8;  // 8% амплитуды (лог газа: разброс ~7.3%)
constexpr int32_t HOLD_RANGE_FRAC_DEN = 100;
// Отпускание: ограниченная полоса переоценки порогового liveZero вокруг
// сохранённого нуля (1% span). Покрывает измеренный дрейф тормоза (~0.55% span)
// и исключает частичное нажатие (>1% span). liveZero — только пороговая база
// транзакции; сохранённый ноль (sz) и рабочий ноль педали не изменяются.
constexpr int32_t RELEASE_REST_OFFSET_NUM = 1;
constexpr int32_t RELEASE_REST_OFFSET_DEN = 100;
constexpr int32_t MAX_PRESS_SPREAD_NUM = 10; // 10% от амплитуды над liveZero
constexpr int32_t MAX_MARGIN_FRAC_NUM = 5;   // 0.5% от амплитуды над liveZero
constexpr int32_t MAX_MARGIN_FRAC_DEN = 1000;
constexpr int32_t MARGIN_K_NUM = 1;          // 0.5*(M-L) внутри плато
constexpr int32_t MARGIN_K_DEN = 2;
constexpr int32_t REACH_FRAC_NUM = 95;       // >=95% отсчётов >= потолка
constexpr int32_t REACH_FRAC_DEN = 100;
constexpr int32_t AUTO_DRIFT_NUM = 1;        // 1% от сохранённого span
constexpr int32_t AUTO_DRIFT_DEN = 100;

inline int32_t clampAbs(int64_t v) {
  if (v < -PedalStorage::RawLimit) return -PedalStorage::RawLimit;
  if (v > PedalStorage::RawLimit) return PedalStorage::RawLimit;
  return (int32_t)v;
}

// Одно 1000-мс окно. Кольцевой буфер НЕ сортируется: статистика работает
// по копии значений в статическом scratch.
struct Window {
  uint32_t t[CAPTURE_SAMPLES];
  int32_t v[CAPTURE_SAMPLES];
  uint8_t head = 0;
  uint8_t count = 0;
  uint32_t firstMs = 0;
  uint32_t lastMs = 0;
  bool started = false;

  void reset() {
    head = count = 0;
    firstMs = lastMs = 0;
    started = false;
  }
  void push(uint32_t now, int32_t value) {
    if (!started) { firstMs = now; started = true; }
    t[head] = now;
    v[head] = value;
    head = (uint8_t)((head + 1) % CAPTURE_SAMPLES);
    if (count < CAPTURE_SAMPLES) ++count;
    lastMs = now;
  }
  bool complete(uint32_t now) const {
    return started && count >= MIN_WINDOW_SAMPLES && now - firstMs >= WINDOW_MS;
  }
  // Статистика по копии; исходный порядок записи сохраняется.
  void stats(int32_t &p05, int32_t &p50, int32_t &p95,
             int32_t &minimum, int32_t &maximum, int32_t &medianNoise,
             int32_t &reachLim) const {
    static int32_t copy[CAPTURE_SAMPLES];
    for (uint8_t i = 0; i < count; ++i) {
      const unsigned src = (unsigned)((head + CAPTURE_SAMPLES - count + i) % CAPTURE_SAMPLES);
      copy[i] = v[src];
    }
    std::nth_element(copy, copy + count / 2, copy + count);
    p50 = copy[count / 2];
    std::nth_element(copy, copy + (count * 5) / 100, copy + count);
    p05 = copy[(count * 5) / 100];
    std::nth_element(copy, copy + (count * 95) / 100, copy + count);
    p95 = copy[(count * 95) / 100];
    minimum = *std::min_element(copy, copy + count);
    maximum = *std::max_element(copy, copy + count);
    static int32_t dev[CAPTURE_SAMPLES];
    for (uint8_t i = 0; i < count; ++i) {
      const unsigned src = (unsigned)((head + CAPTURE_SAMPLES - count + i) % CAPTURE_SAMPLES);
      const int32_t d = v[src] - p50;
      dev[i] = d < 0 ? -d : d;
    }
    std::nth_element(dev, dev + count / 2, dev + count);
    medianNoise = dev[count / 2];
    // Индекс floor(0.05*N): не более 5% отсчётов ниже потолка.
    const unsigned idx = (unsigned)((count * (REACH_FRAC_DEN - REACH_FRAC_NUM)) / REACH_FRAC_DEN);
    std::nth_element(copy, copy + idx, copy + count);
    reachLim = copy[idx];
  }
};

struct Plateau {
  int32_t l = 0;
  int32_t m = 0;
  int32_t h = 0;
  int32_t reachLim = 0;   // сохраняется для КАЖДОГО принятого плато
};

enum Phase : uint8_t {
  Idle = 0, WaitIdle, WaitPress, Hold, WaitRelease,
  WaitReleaseBeforeRetry, Candidate, Preview
};
enum Kind : uint8_t { KindZero = 0, KindMax = 1 };
enum Mode : uint8_t { ModeSingle = 0, ModeMulti = 1 };

struct CalTransaction {
  Phase phase = Idle;
  Kind kind = KindZero;
  Mode mode = ModeSingle;
  int channel = 0;
  bool connected = false;

  uint32_t startMs = 0;
  uint32_t lastAppCmdMs = 0;
  uint32_t phaseMs = 0;
  uint32_t holdMs = 0;
  uint32_t pressSinceMs = 0;
  uint32_t releaseSinceMs = 0;
  bool pressPending = false;
  bool releasePending = false;
  bool earlyReleasePending = false;
  uint32_t earlyReleaseSinceMs = 0;
  int32_t releaseRef = 0;   // E9.1: ограниченный опорный покой для отпускания

  Window window;
  int32_t liveZero = 0;
  int32_t noiseRange = 0;
  int32_t pressThr = 0;
  int32_t releaseThr = 0;
  int32_t calSpikeLimit = 0;
  bool thresholdsReady = false;

  int stagesDone = 0;
  Plateau plateaus[5];
  uint8_t plateauCount = 0;
  Plateau current;
  bool currentValid = false;
  bool holdCaptured = false;

  int32_t candidateZero = 0;
  int32_t candidateTop = 0;
  int64_t topAbs = 0;
  int32_t effectiveZero = 0;
  int32_t effectiveSpan = 0;
  int32_t expectedZ = 0;
  int32_t expectedS = 0;
  bool expectedValid = false;
  bool saveSuccess = false;
  bool autoZeroApplied = false;
  int32_t autoZeroZero = 0;

  Config baseline;
  Config saved;
  bool savedOk = false;

  bool lastAlive[2] = {false, false};
  int32_t lastFiltered[2] = {0, 0};
  uint32_t lastSampleMs[2] = {0, 0};
  bool lastProtocolFail[2] = {false, false};

  char progressLine[176];
  char candidateLine[128];
  bool progressPending = false;
  bool candidatePending = false;

  // E14.2 (§2.4): адресация попыток и запросов. activeA — принятый START/RETRY
  // (значение q); lastQ — верхняя граница q в текущем CDC-сеансе.
  uint32_t activeA = 0;
  uint32_t lastQ = 0;
  char abortLine[128];
  bool abortPending = false;
  char lastAbortReason[16] = {};
  bool lastSampleSeen[2] = {false, false};

  // Запись конфигурации. В прошивке указывается на persistClassified():
  // 1 — записано и доказано (или уже сохранено), 0 — доказанный отказ
  // (прежняя запись), <0 — исход не определён (§2.5). nullptr трактуется как 0.
  int (*writer)(const Config &) = nullptr;
  bool flashBlocked = false;  // E14.2 §2.5: выставляет прошивка при flash=1
  // R3: свежесть выбранного канала непосредственно в точке исполнения команды.
  bool (*signalOk)(int ch, uint32_t now) = nullptr;
  // Откат при отказе датчика/разрыве: вызывающий восстановит config.
  void (*abort)(void) = nullptr;

  static int channelIndex(char c) {
    if (c == 'B' || c == 'b') return 0;
    if (c == 'T' || c == 't') return 1;
    return -1;
  }
  // Все пути записи конфигурации, блокируемые во время транзакции.
  static bool isWriteCommand(const char *cmd) {
    return strncmp(cmd, "SETCUSTOM ", 10) == 0 ||
           strncmp(cmd, "SETCURVE ", 9) == 0 ||
           strncmp(cmd, "SET ", 4) == 0 ||
           strcmp(cmd, "FORMAT") == 0 ||
           strcmp(cmd, "RESET") == 0 ||
           strcmp(cmd, "SAVE") == 0 ||
           strcmp(cmd, "LOAD") == 0;
  }
  bool active() const { return phase != Idle; }
  uint8_t status() const { return active() ? 2 : (savedOk ? 1 : 0); }
  int32_t savedZero(int ch) const { return saved.pedals[ch].zero; }
  int32_t savedSpan(int ch) const { return saved.pedals[ch].span; }
  bool channelKnown(int ch) const { return savedOk && saved.pedals[ch].zeroKnown; }
  uint32_t attempt() const { return active() ? activeA : 0; }
  const char *abortReasonText() const { return lastAbortReason; }

  // E14.2 (§2.4): верхняя граница q сбрасывается при разрыве CDC/DTR вместе с
  // parser/Tx (вызывает прошивка из ветки отключённого CDC).
  void resetAddressing() { lastQ = 0; activeA = 0; }
  // E14.2 (§2.4): адресный GET q=N делит границу q с командами калибровки.
  bool acceptQuery(uint32_t q) {
    if (q == 0 || q <= lastQ) return false;
    lastQ = q;
    return true;
  }

  void noteSaved(const Config &config, bool ok) {
    if (ok) { saved = config; savedOk = true; }
  }
  // Сброс saved-снимка к отсутствию записи (boot при неоднозначном скане §2.5).
  void noteNoSaved(const Config &config) { saved = config; savedOk = false; }
  void noteCommand(uint32_t now) { lastAppCmdMs = now; }

  void resetWindow() { window.reset(); }
  const char *rejectReason = "";  // R4/M4: причина rejected для PROGRESS reason=
  void error(const char *text) {
    snprintf(progressLine, sizeof(progressLine), "ERR %s\n", text);
    progressPending = true;
    if (strcmp(text, "early release") == 0) rejectReason = "early_release";
    else if (strcmp(text, "unstable") == 0) rejectReason = "unstable";
  }
  // E14.2 (§2.4): прерывание активной попытки. Строка формируется до перехода
  // в Idle (a активной попытки), отложенные progress/candidate старой попытки
  // снимаются и не смешиваются с событием прерывания.
  void queueAbort(const char *reason) {
    snprintf(abortLine, sizeof(abortLine), "CAL_ABORT %c kind=%s a=%lu reason=%s\n",
             channel == 0 ? 'B' : 'T', kind == KindZero ? "ZERO" : "MAX",
             (unsigned long)activeA, reason);
    snprintf(lastAbortReason, sizeof(lastAbortReason), "%s", reason);
    abortPending = true;
    progressPending = candidatePending = false;
  }
  void progress(uint32_t now, bool stable, int32_t range) {
    const char *attempt =
        phase == WaitRelease ? "accepted" :
        phase == WaitReleaseBeforeRetry ? "rejected" : "none";
    progressAttempt(now, stable, range, attempt);
  }

  // E9.1: прогресс с явным результатом попытки (для повтора выбросов).
  void progressAttempt(uint32_t now, bool stable, int32_t range, const char *attempt) {
    const char *name = kind == KindZero ? "CAL0_PROGRESS" : "CALMAX_PROGRESS";
    const char *phaseName =
        phase == WaitIdle ? "WAIT_IDLE" :
        phase == WaitPress ? "WAIT_PRESS" :
        phase == Hold ? "HOLD" :
        phase == WaitRelease ? "WAIT_RELEASE" : "WAIT_RELEASE_BEFORE_RETRY";
    // E9.1: остаток удержания до minHoldMs (момент, когда плато может быть
    // принято). При нестабильном усилии отсчёт на нуле — UI показывает
    // «Удерживайте педаль неподвижно».
    unsigned long holdRem = 0;
    if (phase == Hold) {
      const uint32_t mh = minHoldMs();
      const uint32_t el = now - holdMs;
      holdRem = el >= mh ? 0UL : (unsigned long)(mh - el);
    }
    const int total = (kind == KindZero || mode == ModeSingle) ? 1 : 5;
    const unsigned pct = total ? (unsigned)((stagesDone * 100) / total) : 0;
    if (strcmp(attempt, "rejected") == 0 && rejectReason[0] != '\0') {
      snprintf(progressLine, sizeof(progressLine),
          "%s %c stage=%d/%d phase=%s pct=%u stable=%u range=%ld hold=%lu attempt=%s reason=%s a=%lu\n",
          name, channel == 0 ? 'B' : 'T', stagesDone, total, phaseName,
          pct, (unsigned)(stable ? 1 : 0), (long)range, holdRem, attempt, rejectReason,
          (unsigned long)activeA);
    } else {
      snprintf(progressLine, sizeof(progressLine),
          "%s %c stage=%d/%d phase=%s pct=%u stable=%u range=%ld hold=%lu attempt=%s a=%lu\n",
          name, channel == 0 ? 'B' : 'T', stagesDone, total, phaseName,
          pct, (unsigned)(stable ? 1 : 0), (long)range, holdRem, attempt,
          (unsigned long)activeA);
    }
    progressPending = true;
  }

  void deriveThresholds(int32_t p50, int32_t p95, int32_t p05) {
    liveZero = p50;
    noiseRange = p95 - p05;
    if (noiseRange < 0) noiseRange = -noiseRange;
    pressThr = liveZero + std::max(MIN_PRESS_RAW, PRESS_NOISE_K * noiseRange);
    releaseThr = liveZero + std::max(MIN_RELEASE_RAW, RELEASE_NOISE_K * noiseRange);
    // C-02: калибровочный фильтр НЕ зависит от сохранённого span и rejected.
    calSpikeLimit = std::max(MIN_PRESS_RAW, PRESS_NOISE_K * noiseRange);
    thresholdsReady = true;
  }

  // C-02: отсчёт попадает в буфер калибровки по порогам текущей сессии.
  // Нормальные нажатия и отпускания не отбрасываются; отбрасываются только
  // VALUES, лежащие ниже нуля сессии более чем на calSpikeLimit (шум/выброс).
  bool calAccept(int32_t filtered) const {
    if (!thresholdsReady) return true;
    if (phase == WaitIdle) return true;
    return filtered >= liveZero - calSpikeLimit;
  }

  bool begin(Kind k, int ch, Mode m, const Config &effectiveNow,
             uint32_t now, bool usbConnected) {
    if (active() || ch < 0 || ch > 1 || !usbConnected) return false;
    baseline = effectiveNow;
    phase = WaitIdle;
    kind = k;
    channel = ch;
    mode = m;
    connected = usbConnected;
    startMs = lastAppCmdMs = phaseMs = holdMs = now;
    pressSinceMs = releaseSinceMs = 0;
    pressPending = releasePending = false;
    earlyReleasePending = false;
    earlyReleaseSinceMs = 0;
    releaseRef = 0;
    stagesDone = plateauCount = 0;
    currentValid = holdCaptured = false;
    thresholdsReady = false;
    liveZero = noiseRange = pressThr = releaseThr = calSpikeLimit = 0;
    expectedValid = saveSuccess = false;
    autoZeroApplied = false;
    resetWindow();
    progressPending = candidatePending = abortPending = false;
    lastAbortReason[0] = '\0';
    return true;
  }

  // Вызывается на каждом принятом отсчёте реального пути poll/applySample.
  void feed(int ch, int32_t raw, int32_t filtered, uint32_t now,
            bool accepted, bool aliveNow, bool protocolFail) {
    if (ch < 0 || ch > 1) return;
    const uint32_t previousMs = lastSampleMs[ch];
    const bool hadPrevious = lastSampleSeen[ch];
    lastAlive[ch] = aliveNow && accepted && !protocolFail;
    lastFiltered[ch] = filtered;
    lastSampleMs[ch] = now;
    lastSampleSeen[ch] = true;
    lastProtocolFail[ch] = protocolFail;
    if (!active()) return;
    // E14.2 (§2.3): отказ только соседнего канала не откатывает транзакцию
    // выбранного исправного канала.
    if (ch != channel) return;
    if (protocolFail || !accepted || !aliveNow) {
      queueAbort("sensor");
      if (abort) abort();
      return;
    }
    if (hadPrevious && now - previousMs >= SAMPLE_GAP_MS) {
      queueAbort("sensor");
      if (abort) abort();
      return;
    }

    if (phase == WaitIdle) {
      window.push(now, raw);
      if (!window.complete(now)) return;
      int32_t p05, p50, p95, minimum, maximum, medianNoise, reachLim;
      window.stats(p05, p50, p95, minimum, maximum, medianNoise, reachLim);
      const int32_t limit = std::max(ZERO_NOISE_K * noiseRangeGuess(p95, p05), ZERO_ABS_RANGE);
      const bool stable = (p95 - p05) <= std::max(AUTO_ABS_RANGE, limit) &&
                          medianNoise <= AUTO_ABS_RANGE / AUTO_NOISE_K &&
                          (maximum - minimum) <= 4 * AUTO_ABS_RANGE;
      if (!stable) { resetWindow(); progress(now, false, maximum - minimum); return; }
      deriveThresholds(p50, p95, p05);
      if (kind == KindZero) {
        // Ручной ноль: отдельный сценарий, без фаз нажатия/удержания максимума.
        // Стабильный сигнал сам по себе не доказывает отсутствие нагрузки —
        // пользователь подтверждает действие в диалоге.
        for (uint8_t i = 0; i < window.count; ++i)
          if (window.v[i] > releaseThr) { resetWindow(); progress(now, false, maximum - minimum); return; }
        candidateZero = p50;
        topAbs = (int64_t)baseline.pedals[channel].zero + baseline.pedals[channel].span;
        candidateTop = clampAbs(topAbs);
        phase = Candidate;
        emitCandidate();
        return;
      }
      resetWindow();
      phase = WaitPress;
      phaseMs = now;
      progress(now, true, maximum - minimum);
      return;
    }

    if (phase == WaitPress) {
      if (filtered >= pressThr) {
        if (!pressPending) { pressPending = true; pressSinceMs = now; }
        else if (now - pressSinceMs >= PRESS_CONFIRM_MS) {
          pressPending = false;
          phase = Hold;
          phaseMs = holdMs = now;
          holdCaptured = false;
          currentValid = false;
          earlyReleasePending = false;
          earlyReleaseSinceMs = now;
          resetWindow();
          progress(now, true, 0);   // E9.1: переход в удержание
        }
      } else { pressPending = false; pressSinceMs = now; }
      return;
    }

    if (phase == Hold) {
      if (!calAccept(filtered)) return;
      window.push(now, filtered);
      const int32_t sincePress = filtered - liveZero;
      const int32_t fracNum = channel == 0 ? HOLD_RANGE_FRAC_NUM_BRAKE : HOLD_RANGE_FRAC_NUM_GAS;
      const int32_t holdLimit = std::max(HOLD_NOISE_K * noiseRange,
          std::max(int32_t(1), (sincePress * fracNum) / HOLD_RANGE_FRAC_DEN));
      // E9.1: раннее отпускание подтверждается 300 мс (а не одним отсчётом).
      if (filtered < releaseThr && !holdCaptured) {
        if (!earlyReleasePending) { earlyReleasePending = true; earlyReleaseSinceMs = now; }
        else if (now - earlyReleaseSinceMs >= RELEASE_CONFIRM_MS) {
          error("early release");
          enterWaitReleaseBeforeRetry(now);
          return;
        }
      } else { earlyReleasePending = false; earlyReleaseSinceMs = now; }
      if (!holdCaptured && now - holdMs > maxHoldMs() && !window.complete(now)) {
        error("unstable");
        enterWaitReleaseBeforeRetry(now);
        return;
      }
      if (!holdCaptured && now - holdMs >= minHoldMs() && window.complete(now)) {
        int32_t p05, p50, p95, minimum, maximum, medianNoise, reachLim;
        window.stats(p05, p50, p95, minimum, maximum, medianNoise, reachLim);
        // E9.1: стабильность по робастному p95-p05 (а не maximum-minimum).
        if ((p95 - p05) <= holdLimit && filtered >= pressThr) {
          current.l = p05; current.m = p50; current.h = p95;
          current.reachLim = reachLim;   // H-01: сохраняем reachLim плато
          currentValid = true;
          holdCaptured = true;
          phase = WaitRelease;
          phaseMs = now;
          releasePending = false;
          releaseSinceMs = now;
          releaseRef = liveZero;
          progress(now, true, p95 - p05);
        }
      }
      return;
    }

    if (phase == WaitRelease || phase == WaitReleaseBeforeRetry) {
      // E9.1: ограниченная, не накопительная переоценка порогового liveZero
      // в полосе вокруг сохранённого нуля. Частичное нажатие (> полосы) не
      // сдвигает liveZero и не считается отпусканием. Сохранённый ноль и
      // рабочий ноль педали (config.pedals[].zero) не изменяются.
      if (savedOk) {
        const int32_t anchor = savedZero(channel);
        const int32_t off = std::max<int32_t>(MIN_RELEASE_RAW,
            (savedSpan(channel) * RELEASE_REST_OFFSET_NUM) / RELEASE_REST_OFFSET_DEN);
        if (filtered >= anchor - off && filtered <= anchor + off) liveZero = filtered;
      }
      const int32_t releaseThrNow = liveZero + std::max(MIN_RELEASE_RAW, RELEASE_NOISE_K * noiseRange);
      if (filtered < releaseThrNow) {
        if (!releasePending) { releasePending = true; releaseSinceMs = now; }
        else if (now - releaseSinceMs >= RELEASE_CONFIRM_MS) {
          releasePending = false;
          if (phase == WaitReleaseBeforeRetry) {
            currentValid = false;
            holdCaptured = false;
            resetWindow();
            phase = WaitPress;
            phaseMs = now;
            progress(now, false, 0);
          } else {
            if (currentValid && plateauCount < 5) plateaus[plateauCount++] = current;
            currentValid = false;
            holdCaptured = false;
            ++stagesDone;
            resetWindow();
            if (stagesDone >= requiredStages()) { computeCandidate(now); if (phase == Candidate) emitCandidate(); }
            else { phase = WaitPress; phaseMs = now; progress(now, false, 0); }
          }
        }
      } else { releasePending = false; releaseSinceMs = now; }
    }
  }

  static int32_t noiseRangeGuess(int32_t p95, int32_t p05) {
    const int32_t r = p95 - p05;
    return r > 0 ? r : 0;
  }
  uint32_t minHoldMs() const { return channel == 0 ? MIN_HOLD_MS_BRAKE : MIN_HOLD_MS_THROTTLE; }
  uint32_t maxHoldMs() const { return channel == 0 ? MAX_HOLD_MS_BRAKE : MAX_HOLD_MS_THROTTLE; }
  uint32_t sessionLimit() const { return channel == 0 ? SESSION_LIMIT_MS_BRAKE : SESSION_LIMIT_MS_THROTTLE; }
  int requiredStages() const { return (kind == KindMax && mode == ModeMulti) ? 5 : 1; }

  void enterWaitReleaseBeforeRetry(uint32_t now) {
    currentValid = false;
    holdCaptured = false;
    releasePending = false;
    releaseSinceMs = now;
    releaseRef = liveZero;
    phaseMs = now;
    phase = WaitReleaseBeforeRetry;
    resetWindow();
    progress(now, false, 0);
  }

  void computeCandidate(uint32_t now) {
    if (plateauCount == 0) { error("no plateau"); return; }
    int32_t lmin = plateaus[0].l;
    int32_t lmed = plateaus[0].l;
    int64_t asum = 0;
    int weakest = 0;
    for (uint8_t i = 0; i < plateauCount; ++i) {
      asum += (int64_t)plateaus[i].l - liveZero;
      if (plateaus[i].l < lmin) { lmin = plateaus[i].l; weakest = i; }
    }
    int32_t amplitudes[5];
    for (uint8_t i = 0; i < plateauCount; ++i) amplitudes[i] = plateaus[i].l - liveZero;
    std::nth_element(amplitudes, amplitudes + plateauCount / 2, amplitudes + plateauCount);
    const int32_t amed = amplitudes[plateauCount / 2];
    (void)lmed;
    if (amed <= 0 || plateauCount > 1) {
      int32_t medCopy[5];
      for (uint8_t i = 0; i < plateauCount; ++i) medCopy[i] = plateaus[i].l;
      std::nth_element(medCopy, medCopy + plateauCount / 2, medCopy + plateauCount);
      const int32_t medianL = medCopy[plateauCount / 2];
      const int32_t spreadLimit = (amed * MAX_PRESS_SPREAD_NUM) / 100;
      // E9.1: при несогласованности повторяем ТОЛЬКО слабые выбросы, сохраняя
      // принятые плато. Проверка согласованности не ослабляется: все
      // оставленные плато в пределах 10%. Кандидат и 95% reach — по ВСЕМ
      // принятым плато (формула не меняется). Слабый первый нажатый плато
      // также уходит в повтор, если он ниже порога.
      if (medianL - lmin > spreadLimit) {
        const int32_t thresh = medianL - spreadLimit;
        uint8_t kept = 0;
        for (uint8_t i = 0; i < plateauCount; ++i)
          if (plateaus[i].l >= thresh) plateaus[kept++] = plateaus[i];
        plateauCount = kept;
        stagesDone = kept;
        currentValid = false;
        holdCaptured = false;
        earlyReleasePending = false;
        resetWindow();
        phase = WaitPress;
        phaseMs = now;
        progressAttempt(now, false, 0, "rejected");
        return;
      }
    }
    const Plateau &weak = plateaus[weakest];
    const int64_t marginA = ((int64_t)(weak.m - weak.l) * MARGIN_K_NUM) / MARGIN_K_DEN;
    const int64_t marginB = ((int64_t)amed * MAX_MARGIN_FRAC_NUM) / MAX_MARGIN_FRAC_DEN;
    const int64_t margin = std::min<int64_t>(marginA, marginB);
    // H-01: потолок не выше минимального reachLim среди ВСЕХ принятых плато.
    int32_t minReachLim = plateaus[0].reachLim;
    for (uint8_t i = 1; i < plateauCount; ++i)
      if (plateaus[i].reachLim < minReachLim) minReachLim = plateaus[i].reachLim;
    const int64_t cap = std::min<int64_t>((int64_t)lmin + margin, minReachLim);
    candidateTop = clampAbs(cap);
    topAbs = (int64_t)baseline.pedals[channel].zero + baseline.pedals[channel].span;
    candidateZero = liveZero;
    effectiveZero = candidateZero;
    effectiveSpan = candidateTop - effectiveZero;
    if (effectiveSpan < PedalStorage::MinSpan || effectiveSpan > PedalStorage::MaxSpan)
      error("bad span");
    phase = Candidate;
  }

  void emitCandidate() {
    snprintf(candidateLine, sizeof(candidateLine), "%s_CANDIDATE %c z=%ld s=%ld a=%lu\n",
        kind == KindZero ? "CAL0" : "CALMAX", channel == 0 ? 'B' : 'T',
        (long)candidateZero, (long)(kind == KindZero ? candidateTop - candidateZero : effectiveSpan),
        (unsigned long)activeA);
    candidatePending = true;
  }

  static int32_t factorySpan(int ch) { return defaults().pedals[ch].span; }

  // COMMIT: применяет кандидат только в RAM и формирует expected в
  // СОХРАНЁННЫХ координатах (C-01). E14.2 (§2.2 п.2): проверяются обе пары
  // (saved и effective) по строгому rangeValid; недопустимый кандидат уходит
  // в ERR range без Preview, Flash и изменения effective. Сохранённый бит
  // maxknown в Preview никогда не устанавливается.
  const char *commit(Config &config, uint32_t now) {
    if (phase != Candidate) return "ERR cal phase";
    const bool known = channelKnown(channel);
    if (kind == KindZero) {
      effectiveZero = candidateZero;
      // Первый ZERO: effective Preview — та же пара, что пойдёт в saved
      // (ноль + заводской span канала, §2.2 таблица); после known — кандидат.
      effectiveSpan = known ? (candidateTop - candidateZero) : factorySpan(channel);
      expectedZ = candidateZero;
      // Первый ZERO: в saved пишется заводской span канала (даже если ранее
      // был записан SET span); ZERO после known: прежний saved-верх минус ноль.
      expectedS = known ? static_cast<int32_t>(
                              static_cast<int64_t>(savedZero(channel)) + savedSpan(channel) - candidateZero)
                        : factorySpan(channel);
      autoZeroApplied = false;
    } else {
      effectiveZero = baseline.pedals[channel].zero;
      effectiveSpan = candidateTop - effectiveZero;
      // Первый MAX: saved-нулём становится baseline effective-нуль; MAX после
      // known: прежний saved-нуль, компенсация автонуля сохраняется в RAM.
      expectedZ = known ? savedZero(channel) : effectiveZero;
      expectedS = candidateTop - expectedZ;
      autoZeroApplied = (effectiveZero != savedZero(channel));
      autoZeroZero = effectiveZero;
    }
    if (!PedalStorage::rangeValid(expectedZ, expectedS) ||
        !PedalStorage::rangeValid(effectiveZero, effectiveSpan)) {
      expectedValid = false;
      return "ERR range";
    }
    expectedValid = true;
    config.pedals[channel].zero = effectiveZero;
    config.pedals[channel].span = effectiveSpan;
    config.pedals[channel].zeroKnown = true;
    // maxKnown в effective-копии не трогаем: источником DATA является saved.
    phase = Preview;
    phaseMs = now;
    static char reply[80];
    snprintf(reply, sizeof(reply), "OK z=%ld s=%ld", (long)effectiveZero, (long)effectiveSpan);
    return reply;
  }

  void retry(Config &config, uint32_t now) {
    if (!active()) return;
    // E14.2 (§2.3/CAL-04) + remediation R1: принятый Retry всегда возвращает
    // baseline **выбранного канала** в config (Preview-effective снимается),
    // соседнюю effective-пару не трогает; неотправленные события прежней
    // попытки (candidate/progress с прежним a) удаляются.
    config.pedals[channel] = baseline.pedals[channel];
    candidatePending = false;
    progressPending = false;
    if (phase == Hold || phase == WaitRelease || phase == WaitReleaseBeforeRetry) {
      // H-02: неуспешный этап/удержание — отбрасываем плато и ждём свежего
      // отпускания; статистика предыдущих этапов сохраняется.
      currentValid = false;
      holdCaptured = false;
      releasePending = false;
      releaseSinceMs = now;
      phaseMs = now;
      phase = WaitReleaseBeforeRetry;
      resetWindow();
      progress(now, false, 0);
      return;
    }
    // RETRY в Candidate/Preview: полный перезапуск сбора от этапа 1.
    plateauCount = 0;
    stagesDone = 0;
    currentValid = holdCaptured = false;
    expectedValid = false;
    resetWindow();
    thresholdsReady = false;
    phase = WaitIdle;
    phaseMs = startMs;
    progress(now, false, 0);
  }

  void cancel(Config &config, bool keepError = false) {
    if (!active()) return;
    config.pedals[channel] = baseline.pedals[channel];  // R1: откат только выбранного канала
    phase = Idle;
    activeA = 0;
    plateauCount = 0;
    stagesDone = 0;
    expectedValid = false;
    resetWindow();
    char savedError[sizeof(progressLine)];
    bool savedPending = progressPending;
    memcpy(savedError, progressLine, sizeof(progressLine));
    progressPending = candidatePending = false;
    connected = false;
    if (keepError && savedPending) {
      memcpy(progressLine, savedError, sizeof(progressLine));
      progressPending = true;
    }
  }
  // CAL_SAVE: единственная точка записи. Read-back проверяется через GET.
  // E14.2: writer возвращает 1/0/<0 (записано доказано / доказанный отказ /
  // неопределённый исход §2.5). Бит maxKnown ставится только здесь и только
  // для KindMax; ZERO бит не меняет. При неопределённом исходе saved-снимок
  // и бит остаются прежними подтверждёнными (вариант 1А).
  const char *save(Config &config, int32_t z, int32_t s, uint32_t now) {
    if (phase != Preview || !expectedValid) return "ERR cal inactive";
    if (z != expectedZ || s != expectedS) return "ERR stale";
    if (!PedalStorage::rangeValid(z, s)) return "ERR range";
    // R3: свежесть в точке Save — writer при отказе не вызывается.
    if (signalOk && !signalOk(channel, now)) {
      queueAbort("sensor");
      cancel(config);
      if (abort) abort();
      return "ERR sensor";
    }
    // R1 (H1): payload строится только из подтверждённого saved-снимка либо
    // defaults — effective RAM-автонуль соседа во Flash не пишется никогда.
    Config full = savedOk ? saved : defaults();
    full.pedals[channel].zero = z;
    full.pedals[channel].span = s;
    full.pedals[channel].zeroKnown = true;
    if (kind == KindMax) full.pedals[channel].maxKnown = true;
    (void)now;
    const int rc = writer ? writer(full) : 0;
    if (rc < 0) {
      cancel(config);
      return "ERR flash unknown";
    }
    if (rc == 0) {
      cancel(config);
      return "ERR flash";
    }
    noteSaved(full, true);
    // Результат применяется только к выбранному каналу; соседняя effective
    // пара в выходном config остаётся как была на входе.
    config.pedals[channel] = full.pedals[channel];
    if (kind == KindMax && autoZeroApplied) {
      // Для калибровки максимума сохраняются СОХРАНЁННЫЕ координаты;
      // измеренный автоноль переприменяется к эффективной конфигурации
      // выбранного канала (baseline-автоноль, span — до измеренного верха).
      config.pedals[channel].zero = clampAbs(autoZeroZero);
      config.pedals[channel].span = candidateTop - config.pedals[channel].zero;
    }
    saveSuccess = true;
    phase = Idle;
    activeA = 0;
    progressPending = candidatePending = false;
    return "OK";
  }

  void tick(uint32_t now, bool usbConnected) {
    if (!active()) return;
    // Общий таймаут безопасности транзакции и heartbeat сохраняются.
    if (!usbConnected || now - lastAppCmdMs > APP_HEARTBEAT_MS ||
        now - startMs > sessionLimit()) {
      queueAbort(!usbConnected ? "usb_lost"
                   : (now - lastAppCmdMs > APP_HEARTBEAT_MS ? "heartbeat" : "timeout"));
      if (abort) abort();
      return;
    }
    if (phase == Hold && !holdCaptured && now - holdMs > maxHoldMs()) {
      error("unstable");
      enterWaitReleaseBeforeRetry(now);
    }
    // E9.1: по таймауту отпускания НЕ закрываем окно и НЕ переходим в
    // WaitPress — ждём фактического отпускания (защита — session limit выше).
  }

  // E14.2 (§2.4): строгий разбор адресных команд. Неоднозначно разобранные
  // строки получают обычный ERR syntax и не считаются ответом адресной
  // команды; верно разобранный q считается использованным даже при отказе.
  static bool parseUnsigned(const char *&p, uint32_t &out) {
    if (*p < '0' || *p > '9') return false;
    uint64_t v = 0;
    while (*p >= '0' && *p <= '9') {
      v = v * 10 + (uint64_t)(*p - '0');
      if (v > 0xFFFFFFFFull) return false;
      ++p;
    }
    out = static_cast<uint32_t>(v);
    return true;
  }
  static bool expectLit(const char *&p, const char *lit) {
    const size_t n = strlen(lit);
    if (strncmp(p, lit, n) != 0) return false;
    p += n;
    return true;
  }
  static bool skipSpaces(const char *&p) {
    if (*p != ' ') return false;
    while (*p == ' ') ++p;
    return true;
  }
  static const char *reasonOf(const char *reply) {
    return strncmp(reply, "ERR ", 4) == 0 ? reply + 4 : reply;
  }

  // Разбор новых команд. Возвращает nullptr, если команда не ours.
  const char *handle(const char *cmd, Config &config, uint32_t now,
                     bool usbConnected) {
    static char reply[224];
    if (strncmp(cmd, "CAL0 ", 5) == 0 || strncmp(cmd, "CALMAX ", 7) == 0) {
      snprintf(reply, sizeof(reply), "ERR deprecated use CAL*_START");
      return reply;
    }
    const bool isZero = strncmp(cmd, "CAL0_", 5) == 0;
    const bool isMax = strncmp(cmd, "CALMAX_", 7) == 0;
    if (!isZero && !isMax) return nullptr;
    const char *tail = cmd + (isZero ? 5 : 7);
    enum Op { OpNone, OpStart, OpCommit, OpRetry, OpCancel } op = OpNone;
    const char *opWord = "";
    unsigned opLen = 0;
    if (strncmp(tail, "START", 5) == 0) { op = OpStart; opWord = "START"; opLen = 5; }
    else if (strncmp(tail, "COMMIT", 6) == 0) { op = OpCommit; opWord = "COMMIT"; opLen = 6; }
    else if (strncmp(tail, "RETRY", 5) == 0) { op = OpRetry; opWord = "RETRY"; opLen = 5; }
    else if (strncmp(tail, "CANCEL", 6) == 0) { op = OpCancel; opWord = "CANCEL"; opLen = 6; }
    if (op == OpNone) return nullptr;
    char opName[24];
    snprintf(opName, sizeof(opName), "%s_%s", isZero ? "CAL0" : "CALMAX", opWord);
    const char *p = tail + opLen;
    const char *syntaxReply = "ERR syntax";
    if (!skipSpaces(p)) return syntaxReply;
    const int ch = channelIndex(*p);
    if (ch < 0) return syntaxReply;
    ++p;
    Mode mode = ModeSingle;
    if (op == OpStart && isMax) {
      if (!skipSpaces(p)) return syntaxReply;
      if (strncmp(p, "SINGLE", 6) == 0 && (p[6] == ' ' || p[6] == '\0')) { mode = ModeSingle; p += 6; }
      else if (strncmp(p, "MULTI", 5) == 0 && (p[5] == ' ' || p[5] == '\0')) { mode = ModeMulti; p += 5; }
      else return syntaxReply;
    }
    uint32_t q = 0;
    uint32_t a = 0;
    if (op == OpStart) {
      if (!skipSpaces(p) || !expectLit(p, "q=") || !parseUnsigned(p, q) || *p != '\0' || q == 0)
        return syntaxReply;
    } else {
      if (!skipSpaces(p) || !expectLit(p, "a=") || !parseUnsigned(p, a) ||
          !skipSpaces(p) || !expectLit(p, "q=") || !parseUnsigned(p, q) ||
          *p != '\0' || q == 0)
        return syntaxReply;
    }
    const char chName = ch == 0 ? 'B' : 'T';
    const uint32_t aReq = op == OpStart ? 0 : a;
    if (q <= lastQ) {
      snprintf(reply, sizeof(reply), "ERR cal stale op=%s ch=%c a=%lu q=%lu",
               opName, chName, (unsigned long)aReq, (unsigned long)q);
      return reply;
    }
    lastQ = q;  // верно разобранный новый q использован даже при отказе ниже
    // R4/M4: допустимы только пары B SINGLE / T MULTI.
    if (op == OpStart && isMax &&
        !((ch == 0 && mode == ModeSingle) || (ch == 1 && mode == ModeMulti))) {
      snprintf(reply, sizeof(reply), "ERR syntax op=%s ch=%c a=0 q=%lu",
               opName, chName, (unsigned long)q);
      return reply;
    }
    if (op == OpStart && flashBlocked) {
      snprintf(reply, sizeof(reply), "ERR flash unknown op=%s ch=%c a=0 q=%lu",
               opName, chName, (unsigned long)q);
      return reply;
    }
    if (op == OpStart) {
      // R3: START требует пригодный свежий выбранный канал в точке исполнения.
      if (signalOk && !signalOk(ch, now)) {
        snprintf(reply, sizeof(reply), "ERR sensor op=%s ch=%c a=0 q=%lu",
                 opName, chName, (unsigned long)q);
        return reply;
      }
      if (active() || !begin(isZero ? KindZero : KindMax, ch, mode, config, now, usbConnected)) {
        snprintf(reply, sizeof(reply), "ERR cal busy op=%s ch=%c a=0 q=%lu",
                 opName, chName, (unsigned long)q);
        return reply;
      }
      activeA = q;
      noteCommand(now);
      progress(now, false, 0);
      snprintf(reply, sizeof(reply), "OK op=%s ch=%c a=%lu q=%lu",
               opName, chName, (unsigned long)q, (unsigned long)q);
      return reply;
    }
    if (!active() || channel != ch || (isZero ? kind != KindZero : kind != KindMax) || a != activeA) {
      snprintf(reply, sizeof(reply), "ERR %s op=%s ch=%c a=%lu q=%lu",
               active() ? "cal stale" : "cal inactive", opName, chName,
               (unsigned long)a, (unsigned long)q);
      return reply;
    }
    noteCommand(now);
    if (op == OpCancel) {
      const uint32_t served = activeA;
      cancel(config);
      snprintf(reply, sizeof(reply), "OK op=%s ch=%c a=%lu q=%lu",
               opName, chName, (unsigned long)served, (unsigned long)q);
      return reply;
    }
    if (op == OpCommit) {
      // R3: свежесть непосредственно перед COMMIT; при отказе — abort-путь
      // выбранного канала, effective Preview не применяется.
      if (signalOk && !signalOk(channel, now)) {
        const uint32_t served = activeA;
        queueAbort("sensor");
        cancel(config);
        if (abort) abort();
        snprintf(reply, sizeof(reply), "ERR sensor op=%s ch=%c a=%lu q=%lu",
                 opName, chName, (unsigned long)served, (unsigned long)q);
        return reply;
      }
      const char *r = commit(config, now);
      if (strncmp(r, "OK", 2) == 0) {
        snprintf(reply, sizeof(reply),
                 "OK op=%s ch=%c a=%lu q=%lu z=%ld s=%ld sz=%ld ss=%ld",
                 opName, chName, (unsigned long)activeA, (unsigned long)q,
                 (long)effectiveZero, (long)effectiveSpan,
                 (long)expectedZ, (long)expectedS);
      } else {
        snprintf(reply, sizeof(reply), "ERR %s op=%s ch=%c a=%lu q=%lu",
                 reasonOf(r), opName, chName, (unsigned long)activeA, (unsigned long)q);
      }
      return reply;
    }
    // RETRY: принятая попытка получает новый a (=q) до событий нового a.
    activeA = q;
    retry(config, now);
    snprintf(reply, sizeof(reply), "OK op=%s ch=%c a=%lu q=%lu",
             opName, chName, (unsigned long)q, (unsigned long)q);
    return reply;
  }

  const char *handleSave(const char *cmd, Config &config, uint32_t now) {
    static char reply[192];
    if (strncmp(cmd, "CAL_SAVE ", 9) != 0) return nullptr;
    const char *p = cmd + 9;
    const char *syntaxReply = "ERR syntax";
    const int ch = channelIndex(*p);
    if (ch < 0) return syntaxReply;
    ++p;
    if (!skipSpaces(p)) return syntaxReply;
    char *end = nullptr;
    errno = 0;
    const long z = strtol(p, &end, 10);
    if (end == p || *end != ' ' || errno == ERANGE) return syntaxReply;
    p = end;
    if (!skipSpaces(p)) return syntaxReply;
    errno = 0;
    const long s = strtol(p, &end, 10);
    if (end == p || errno == ERANGE) return syntaxReply;
    p = end;
    uint32_t a = 0;
    uint32_t q = 0;
    if (!skipSpaces(p) || !expectLit(p, "a=") || !parseUnsigned(p, a) ||
        !skipSpaces(p) || !expectLit(p, "q=") || !parseUnsigned(p, q) ||
        *p != '\0' || q == 0)
      return syntaxReply;
    const char chName = ch == 0 ? 'B' : 'T';
    if (q <= lastQ) {
      snprintf(reply, sizeof(reply), "ERR cal stale op=CAL_SAVE ch=%c a=%lu q=%lu",
               chName, (unsigned long)a, (unsigned long)q);
      return reply;
    }
    lastQ = q;
    if (!active() || channel != ch || a != activeA) {
      snprintf(reply, sizeof(reply), "ERR %s op=CAL_SAVE ch=%c a=%lu q=%lu",
               active() ? "cal stale" : "cal inactive", chName,
               (unsigned long)a, (unsigned long)q);
      return reply;
    }
    if (phase != Preview) {
      snprintf(reply, sizeof(reply), "ERR cal inactive op=CAL_SAVE ch=%c a=%lu q=%lu",
               chName, (unsigned long)a, (unsigned long)q);
      return reply;
    }
    if (flashBlocked) {
      snprintf(reply, sizeof(reply), "ERR flash unknown op=CAL_SAVE ch=%c a=%lu q=%lu",
               chName, (unsigned long)a, (unsigned long)q);
      return reply;
    }
    noteCommand(now);
    const uint32_t served = activeA;
    const char *r = save(config, (int32_t)z, (int32_t)s, now);
    if (strncmp(r, "OK", 2) == 0) {
      snprintf(reply, sizeof(reply), "OK op=CAL_SAVE ch=%c a=%lu q=%lu",
               chName, (unsigned long)served, (unsigned long)q);
    } else {
      snprintf(reply, sizeof(reply), "ERR %s op=CAL_SAVE ch=%c a=%lu q=%lu",
               reasonOf(r), chName, (unsigned long)served, (unsigned long)q);
    }
    return reply;
  }
};

// Один объект на единицу трансляции: прошивка и тестовый стенд — отдельные
// программы; в рамках одной прошивки транзакция только одна.
static CalTransaction calTx;

}  // namespace PedalCal
