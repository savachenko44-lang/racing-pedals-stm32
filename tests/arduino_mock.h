// Mock Arduino functions for host-based firmware testing.
// Provides controllable digitalRead/digitalWrite/delayMicroseconds/millis/pinMode
// so Hx711Pedal::readRaw and processSample can be tested without physical hardware.

#pragma once

#include <cstdint>

namespace arduino_mock {

// Arduino constants
constexpr uint8_t HIGH = 0x1;
constexpr uint8_t LOW = 0x0;
constexpr uint8_t INPUT_PULLUP = 0x2;
constexpr uint8_t INPUT = 0x0;
constexpr uint8_t OUTPUT = 0x1;

// E9.6: mock CMSIS PRIMASK для host-тестов readRaw.
uint32_t primaskValue = 0;
inline uint32_t __get_PRIMASK() { return primaskValue; }
inline void __disable_irq() { primaskValue = 1; }
inline void __set_PRIMASK(uint32_t value) { primaskValue = value; }

// Digital pin states
uint8_t digitalReadValue = HIGH;   // default: no data ready
uint8_t lastDigitalWritePin = 0;
uint8_t lastDigitalWriteValue = 0;
uint32_t delayMicrosValue = 0;

// Queue of digitalRead values for multi-call sequences (e.g. 24-bit + 25th pulse)
uint8_t digitalReadQueue[64];
uint8_t digitalReadQueueLen = 0;
uint8_t digitalReadQueueIdx = 0;

// millis mock
uint32_t millisValue = 0;
void (*beforeMillisRead)() = nullptr;

inline void pinMode(uint8_t, uint8_t) {}
inline void digitalWrite(uint8_t pin, uint8_t val) {
  lastDigitalWritePin = pin;
  lastDigitalWriteValue = val;
}
inline uint8_t digitalRead(uint8_t) {
  if (digitalReadQueueIdx < digitalReadQueueLen)
    return digitalReadQueue[digitalReadQueueIdx++];
  return digitalReadValue;
}
inline void delayMicroseconds(uint32_t us) { delayMicrosValue += us; }
inline uint32_t millis() {
  if (beforeMillisRead) beforeMillisRead();
  return millisValue;
}

inline void digitalReadSetQueue(const uint8_t *values, uint8_t len) {
  for (uint8_t i = 0; i < len; ++i) digitalReadQueue[i] = values[i];
  digitalReadQueueLen = len;
  digitalReadQueueIdx = 0;
}
inline void digitalReadSetSingle(uint8_t val) {
  digitalReadValue = val;
  digitalReadQueueLen = 0;
  digitalReadQueueIdx = 0;
}

}  // namespace arduino_mock

// Bring mock names into global scope for Hx711Pedal compatibility
using arduino_mock::digitalRead;
using arduino_mock::digitalWrite;
using arduino_mock::delayMicroseconds;
using arduino_mock::millis;
using arduino_mock::pinMode;
using arduino_mock::HIGH;
using arduino_mock::LOW;
using arduino_mock::INPUT_PULLUP;
using arduino_mock::INPUT;
using arduino_mock::OUTPUT;
using arduino_mock::__get_PRIMASK;
using arduino_mock::__disable_irq;
using arduino_mock::__set_PRIMASK;
