#pragma once

#include <math.h>
#include "pedal_storage.h"

constexpr uint32_t SampleTimeoutMs = 150;

inline bool sampleFresh(uint32_t now, uint32_t lastSample) {
  return now - lastSample < SampleTimeoutMs;
}

// E9.4: шесть встроенных пресетов (ID 1..3), индивидуальных для канала.
// Узлы равномерны по нормализованному входному сигналу после DZ.
// Значения утверждены владельцем (стартовые).
constexpr uint16_t kBrakeTrail[PedalStorage::PointCount] =
    {0, 1602, 6086, 14094, 22422, 32031, 42281, 53172, 65535};
constexpr uint16_t kBrakeProgressive[PedalStorage::PointCount] =
    {0, 4485, 10571, 17617, 25945, 35234, 44844, 55093, 65535};
constexpr uint16_t kBrakeThreshold[PedalStorage::PointCount] =
    {0, 12813, 24344, 34594, 43562, 51250, 57015, 61500, 65535};
constexpr uint16_t kGasSmooth[PedalStorage::PointCount] =
    {0, 5766, 14735, 26906, 38437, 48687, 56375, 61500, 65535};
constexpr uint16_t kGasPartial[PedalStorage::PointCount] =
    {0, 9610, 19860, 29469, 36516, 41320, 46445, 56695, 65535};
constexpr uint16_t kGasProgressive[PedalStorage::PointCount] =
    {0, 2563, 7047, 13453, 21781, 32031, 43562, 54453, 65535};

// E9.4: массив точек встроенного пресета по каналу и ID. nullptr — не пресет.
inline const uint16_t *presetPoints(uint8_t channel, uint8_t curve) {
  using namespace PedalStorage;
  if (channel == 0) {
    switch (curve) {
      case 1: return kBrakeTrail;
      case 2: return kBrakeProgressive;
      case 3: return kBrakeThreshold;
      default: return nullptr;
    }
  }
  if (channel == 1) {
    switch (curve) {
      case 1: return kGasSmooth;
      case 2: return kGasPartial;
      case 3: return kGasProgressive;
      default: return nullptr;
    }
  }
  return nullptr;
}

// E9.4: channel ОБЯЗАТЕЛЬНЫЙ (без значения по умолчанию). 0 = тормоз, 1 = газ.
// Linear (curve 0) учитывает DZ; пресеты/USER — 9-точечная интерполяция.
inline uint16_t pedalAxis(const PedalStorage::PedalConfig &pedal, int32_t filtered,
                         uint8_t channel) {
  using namespace PedalStorage;
  const int32_t travel = filtered - pedal.zero;
  const int32_t dead = pedal.span * pedal.deadzone / 100;
  const uint16_t *pts =
      pedal.curve == UserCurve ? pedal.points : presetPoints(channel, pedal.curve);
  if (travel <= dead) return pts ? pts[0] : 0;
  if (travel >= pedal.span) return pts ? pts[PointCount - 1] : AxisMax;

  const float t = (float)(travel - dead) / (pedal.span - dead);
  float output;
  if (pts) {
    const float position = t * (PointCount - 1);
    // Rounding t to 1.0 in single precision must not index past the array.
    const unsigned index = position < PointCount - 1 ? (unsigned)position : PointCount - 2;
    output = pts[index] + (pts[index + 1] - pts[index]) * (position - index);
  } else {
    output = AxisMax * t;   // Linear
  }
  // E10: защита от выхода за диапазон из-за округления float.
  if (output >= (float)AxisMax) return AxisMax;
  return (uint16_t)(output + 0.5f);
}