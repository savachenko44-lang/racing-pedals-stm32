#pragma once

#include <cassert>
#include <cstring>
#include <string>

struct USBEndpointInfo {
  uint8_t address;
  unsigned pmaSize;
};

struct USBPart { USBEndpointInfo endpoints[1]; };
static USBPart usbHIDPart = {{{0, 64}}};
static USBPart usbSerialPart = {{{1, 64}}};

struct USBCompositeSerial {
  bool connected = true;
  std::string input;

  bool isConnected() const { return connected; }
  unsigned available() const { return static_cast<unsigned>(input.size()); }
  int read() {
    const char c = input.front();
    input.erase(0, 1);
    return c;
  }
};

struct USBCompositeDevice {
  bool ready = true;

  bool isReady() const { return ready; }
  void setProductId(uint16_t) {}
  void setManufacturerString(const char *) {}
  void setProductString(const char *) {}
  void clear() {}
};

static USBCompositeDevice USBComposite;
constexpr int HID_JOYSTICK = 0;

struct USBHID {
  void begin(USBCompositeSerial &, int) {}
  void begin(USBCompositeSerial &, const uint8_t *, unsigned) {}
};

// Tests observe the axes handed to the USB sender. The hardware report
// layout is verified separately in the STM32 build, not modelled here.
struct AxisReport { uint16_t x, y; };

class HIDJoystick {
 public:
  explicit HIDJoystick(USBHID &) {}
  void begin() {}
  void setManualReportMode(bool) {}
  void position(uint16_t x, uint16_t y) { joyReport = {x, y}; }

 protected:
  AxisReport joyReport = {};
};

static AxisReport sentAxes = {};
static unsigned sentAxisReports = 0;
static uint8_t sentReport[8] = {};
static unsigned sentReportLen = 0;
// E10.1: -1 = штатный возврат длины; >=0 = принудительный возврат (0/частичный).
static int sendReturnOverride = -1;

inline unsigned usb_generic_send_from_buffer(USBEndpointInfo *, const uint8_t *data,
                                             unsigned length) {
  assert(length == 5);  // E10: reportID + X(uint16) + Y(uint16)
  if (sendReturnOverride >= 0) return static_cast<unsigned>(sendReturnOverride);
  sentReportLen = length;
  std::memcpy(sentReport, data, length);
  std::memcpy(&sentAxes, data + 1, sizeof(sentAxes));
  ++sentAxisReports;
  return length;
}

static std::string cdcOutput;
static uint32_t nextCdcWriteDelayMs = 0;

inline unsigned composite_cdcacm_tx(const uint8_t *data, unsigned length) {
  cdcOutput.append(reinterpret_cast<const char *>(data), length);
  arduino_mock::millisValue += nextCdcWriteDelayMs;
  nextCdcWriteDelayMs = 0;
  return length;
}
