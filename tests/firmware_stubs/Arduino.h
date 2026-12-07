#pragma once

#include "../arduino_mock.h"

enum { PA1 = 1, PA3 = 3, PB8 = 24, PB9 = 25, PC13 = 45 };

template <typename T, typename Low, typename High>
T constrain(T value, Low low, High high) {
  return value < low ? low : value > high ? high : value;
}

inline void delay(uint32_t) {}
