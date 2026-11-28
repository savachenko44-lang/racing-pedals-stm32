#pragma once

#include <math.h>
#include "pedal_storage.h"

constexpr uint32_t SampleTimeoutMs = 150;

inline bool sampleFresh(uint32_t now, uint32_t lastSample) {
  return now - lastSample < SampleTimeoutMs;
}

inline uint16_t pedalAxis(const PedalStorage::PedalConfig &pedal, int32_t filtered) {
  using namespace PedalStorage;
  const int32_t travel = filtered - pedal.zero;
  const int32_t dead = pedal.span * pedal.deadzone / 100;
  if (travel <= dead) return pedal.curve == UserCurve ? pedal.points[0] : 0;
  if (travel >= pedal.span)
    return pedal.curve == UserCurve ? pedal.points[PointCount - 1] : AxisMax;

  const float t = (float)(travel - dead) / (pedal.span - dead);
  float output;
  switch (pedal.curve) {
    case UserCurve: {
      const float position = t * (PointCount - 1);
      // Rounding t to 1.0 in single precision must not index past the array.
      const unsigned index = position < PointCount - 1 ? (unsigned)position : PointCount - 2;
      output = pedal.points[index] +
               (pedal.points[index + 1] - pedal.points[index]) * (position - index);
      break;
    }
    case 1: output = AxisMax * (t * t); break;
    case 2: output = AxisMax * sqrtf(t); break;
    case 3: output = AxisMax * (t * t * (3.0f - 2.0f * t)); break;
    default: output = AxisMax * t; break;
  }
  return (uint16_t)(output + 0.5f);
}
