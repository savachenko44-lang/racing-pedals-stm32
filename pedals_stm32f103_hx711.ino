/*
 * ============================================================
 *  ПЕДАЛИ ДЛЯ СИМРЕЙСИНГА
 *  STM32F103C8T6 (Blue Pill) + 2 x HX711, перемычка RATE = 80 Гц
 *
 *  Версия: 1.1
 *
 *  USB HID: X = тормоз, Y = газ.
 *  Характеристика настраивается (мёртвая зона, кривая), разрешение 0..1023.
 *
 *  Настройка с ПК по USB CDC (виртуальный COM-порт): PedalsConfig 1.1
 *
 *  Arduino IDE: "Generic STM32F1 series" -> Blue Pill F103C8,
 *  USB support: "HID (USBComposite)" (через STLink/Serial upload).
 * ============================================================
 */

#include <Arduino.h>
#include <USBComposite.h>
#include <EEPROM.h>
#include <wirish_debug.h>   // enableDebugPorts(): не отключать SWD
#include <libmaple/usb.h>
#include <errno.h>
#include "pedal_curve.h"

// ---------------- версия прошивки ----------------
static const char FIRMWARE_VERSION[] = "1.1";
using namespace PedalStorage;

// ---------------- пины ----------------
constexpr uint8_t PIN_BRAKE_DT  = PA0;
constexpr uint8_t PIN_BRAKE_SCK = PA1;
constexpr uint8_t PIN_THR_DT    = PA2;
constexpr uint8_t PIN_THR_SCK   = PA3;
constexpr uint8_t PIN_LED       = PC13;   // на Blue Pill горит при LOW

// ---------------- параметры ----------------
constexpr uint8_t ZERO_SAMPLES = 32;

// ---------------- USB ----------------
USBCompositeSerial CompositeSerial;
USBHID HID;

class PedalJoystick : public HIDJoystick {
public:
  explicit PedalJoystick(USBHID &hid) : HIDJoystick(hid) {}

  void sendAxes(USBEndpointInfo &endpoint, uint16_t x, uint16_t y) {
    position(x, y);
    // HID reports are fixed-length. The library's buffered sender would
    // follow one report with an empty packet, consuming the next HID poll.
    usb_generic_send_from_buffer(&endpoint, reinterpret_cast<uint8_t *>(&joyReport), sizeof(joyReport));
  }
};

PedalJoystick joystick(HID);

// ============================================================
//  Один канал HX711
// ============================================================
struct Hx711Pedal : PedalConfig {
  uint8_t  dtPin    = 0;
  uint8_t  sckPin   = 0;
  int32_t  filtered = 0;
  uint32_t lastMs   = 0;
  bool     valid    = false;

  int32_t  hist[3]  = {0, 0, 0};   // последние 3 сырых отсчёта
  uint8_t  histN    = 0;
  uint32_t rejected = 0;           // сколько отсчётов забраковано

  int32_t zeroSamples[ZERO_SAMPLES];
  uint8_t zeroCount = 0;

  void begin(uint8_t dt, uint8_t sck) {
    dtPin  = dt;
    sckPin = sck;

    pinMode(dtPin, INPUT_PULLUP);  // обрыв датчика -> HIGH -> "нет данных"
    pinMode(sckPin, OUTPUT);
    digitalWrite(sckPin, LOW);     // HIGH дольше 60 мкс усыпляет HX711
  }

  bool ready() const { return digitalRead(dtPin) == LOW; }

  bool readRaw(int32_t &out) {
    if (!ready()) return false;

    uint32_t bits = 0;
    for (uint8_t i = 0; i < 24; ++i) {
      digitalWrite(sckPin, HIGH);
      delayMicroseconds(1);
      bits = (bits << 1) | (digitalRead(dtPin) ? 1u : 0u);
      digitalWrite(sckPin, LOW);
      delayMicroseconds(1);
    }

    digitalWrite(sckPin, HIGH);
    delayMicroseconds(1);
    digitalWrite(sckPin, LOW);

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

  void startZero() {
    zeroCount = histN = 0;
    valid = false;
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

  bool poll() {
    int32_t raw;
    if (!readRaw(raw)) return false;

    if (raw <= -RawLimit || raw >= RawLimit) {
      ++rejected;
      return true;
    }
    const uint32_t now = millis();
    if (!sampleFresh(now, lastMs)) startZero();
    lastMs = now;
    if (!zeroKnown) {
      collectZero(raw);
      return true;
    }
    valid = true;

    hist[0] = hist[1];
    hist[1] = hist[2];
    hist[2] = raw;

    if (histN < 3) {
      ++histN;
      filtered = raw;
    } else {
      const int32_t med = median3(hist[0], hist[1], hist[2]);
      const int32_t dev = (raw > med) ? (raw - med) : (med - raw);
      if (dev > span / 2) ++rejected;

      const int32_t step = (med > filtered) ? (med - filtered) : (filtered - med);
      if (step > span / 400) filtered = med;
      else filtered += (med - filtered) / 4;
    }

    return true;
  }

  bool alive(uint32_t now) const {
    return valid && sampleFresh(now, lastMs);
  }

  uint16_t axis(uint32_t now) const {
    return alive(now) ? pedalAxis(*this, filtered) : 0;
  }
};

Hx711Pedal brake;
Hx711Pedal throttle;

static bool usbTxReady(uint8_t endpoint) {
  // USBComposite's send routines spin while a previous packet (or its
  // zero-length flush) is in flight. Leave it to the next loop instead.
  return USBComposite.isReady() &&
         (USB_BASE->EP[endpoint] & (USB_EP_STAT_TX | USB_EP_CTR_TX)) == USB_EP_STAT_TX_NAK;
}

static void reportAxes(uint16_t x, uint16_t y, uint32_t now) {
  static uint16_t lastX = 0xFFFF, lastY = 0xFFFF;
  static uint32_t lastSendMs = 0;
  if (!USBComposite.isReady()) {
    lastX = lastY = 0xFFFF;
    return;
  }
  if (x == lastX && y == lastY && now - lastSendMs < 500) return;
  USBEndpointInfo &endpoint = usbHIDPart.endpoints[0];
  if (!usbTxReady(endpoint.address)) return;
  joystick.sendAxes(endpoint, x, y);
  lastX = x;
  lastY = y;
  lastSendMs = now;
}

// The two last 1 KiB pages of the STM32F103C8 are reserved for the journal.
extern "C" const uint32_t _lm_rom_img_cfgp;

struct ConfigFlash {
  static uint32_t address(unsigned page, unsigned offset = 0) {
    return 0x0800F800 + page * PageSize + offset;
  }
  static bool available() {
    // Last loadable word in the STM32F1 Generic C8 linker script.
    return reinterpret_cast<uintptr_t>(&_lm_rom_img_cfgp) + sizeof(uint32_t) <= address(0);
  }
  uint16_t read(unsigned page, unsigned offset) const {
    return *reinterpret_cast<volatile const uint16_t *>(address(page, offset));
  }
  bool program(unsigned page, unsigned offset, uint16_t word) {
    return FLASH_ProgramHalfWord(address(page, offset), word) == FLASH_COMPLETE;
  }
  bool erase(unsigned page) {
    if (FLASH_ErasePage(address(page)) != FLASH_COMPLETE) return false;
    for (unsigned offset = 0; offset < PageSize; offset += 2)
      if (read(page, offset) != 0xFFFF) return false;
    return true;
  }
};

static ConfigFlash configFlash;
static Journal<ConfigFlash> journal(configFlash);
static Hx711Pedal *const channels[] = {&brake, &throttle};

static Config currentConfig() {
  return {{brake, throttle}};
}

static void applyConfig(const Config &config) {
  for (unsigned i = 0; i < 2; ++i) {
    Hx711Pedal &pedal = *channels[i];
    static_cast<PedalConfig &>(pedal) = config.pedals[i];
    if (!pedal.zeroKnown) pedal.startZero();
  }
}

static bool persistConfig(const Config &config) {
  if (!ConfigFlash::available()) return false;
  FLASH_Unlock();
  const bool saved = journal.save(config);
  FLASH_Lock();
  if (saved) applyConfig(config);
  return saved;
}

static bool loadConfig() {
  if (!ConfigFlash::available()) {
    applyConfig(defaults());
    return false;
  }
  Config config;
  const bool legacy = journal.load(config);
  applyConfig(config);
  return !legacy || persistConfig(config);
}

// ============================================================
//  Команды по Serial
// ============================================================
static char cmdBuf[97];
static uint8_t cmdLength = 0;
static bool cmdOverflow = false;
bool streaming = false;
uint32_t lastStreamMs = 0;
static char txLine[256];
static unsigned txLength = 0, txSent = 0;

static void queueReply(const char *line) {
  txLength = snprintf(txLine, sizeof(txLine), "%s\n", line);
  txSent = 0;
}

static bool txBusy() {
  return txSent < txLength;
}

static void flushReply() {
  if (!txBusy() || !usbTxReady(usbSerialPart.endpoints[0].address)) return;
  const unsigned packet = usbSerialPart.endpoints[0].pmaSize;
  txSent += composite_cdcacm_tx(reinterpret_cast<const uint8_t *>(txLine + txSent),
                               min(packet, txLength - txSent));
}

static void pointsCsv(const Hx711Pedal &pedal, char *text) {
  for (unsigned i = 0; i < PointCount; ++i)
    text += sprintf(text, i ? ",%u" : "%u", (unsigned)pedal.points[i]);
}

static void sendStatus(uint32_t now) {
  char b[PointCount * 5], t[PointCount * 5];
  pointsCsv(brake, b);
  pointsCsv(throttle, t);
  const int size = snprintf(txLine, sizeof(txLine),
      "DATA ver=%s zB=%ld sB=%ld dB=%u cB=%u rawB=%ld axB=%u rejB=%lu"
      " zT=%ld sT=%ld dT=%u cT=%u rawT=%ld axT=%u rejT=%lu"
      " validB=%u validT=%u customB=%s customT=%s\n",
      FIRMWARE_VERSION,
      (long)brake.zero, (long)brake.span, (unsigned)brake.deadzone, (unsigned)brake.curve,
      (long)brake.filtered, (unsigned)brake.axis(now), (unsigned long)brake.rejected,
      (long)throttle.zero, (long)throttle.span, (unsigned)throttle.deadzone, (unsigned)throttle.curve,
      (long)throttle.filtered, (unsigned)throttle.axis(now), (unsigned long)throttle.rejected,
      (unsigned)brake.alive(now), (unsigned)throttle.alive(now), b, t);
  if (size < 0 || size >= (int)sizeof(txLine)) queueReply("ERR status");
  else { txLength = size; txSent = 0; }
}

static int pedalIndex(char value) {
  switch (value) {
    case 'B': case 'b': return 0;
    case 'T': case 't': return 1;
    default: return -1;
  }
}

static const char *setPoints(const char *input, PedalConfig &pedal) {
  for (unsigned i = 0; i < PointCount; ++i) {
    if (!*input) return "ERR count";
    char *end;
    errno = 0;
    const long value = strtol(input, &end, 10);
    if (end == input || errno == ERANGE || value < 0 || value > AxisMax) return "ERR value";
    if (*end != (i == PointCount - 1 ? '\0' : ',')) return "ERR count";
    pedal.points[i] = value;
    input = end + 1;
  }
  return nullptr;
}

static const char *setFields(char *fields, Config &config) {
  char *next;
  for (char *token = strtok_r(fields, " \t", &next); token;
       token = strtok_r(nullptr, " \t", &next)) {
    char *equals = strchr(token, '=');
    if (!equals || equals <= token + 1) return "ERR syntax";
    const int index = pedalIndex(equals[-1]);
    if (index < 0) return "ERR pedal";
    equals[-1] = '\0';
    char *end;
    errno = 0;
    const long value = strtol(equals + 1, &end, 10);
    if (end == equals + 1 || *end || errno == ERANGE) return "ERR value";
    PedalConfig &pedal = config.pedals[index];
    if (strcmp(token, "dz") == 0) pedal.deadzone = constrain(value, 0, MaxDeadzone);
    else if (strcmp(token, "curve") == 0) pedal.curve = constrain(value, 0, UserCurve);
    else if (strcmp(token, "span") == 0) {
      if (value < MinSpan) return "ERR small span";
      if (value > MaxSpan) return "ERR large span";
      pedal.span = value;
    } else return "ERR field";
  }
  return nullptr;
}

static void handleCommand(char *cmd, uint32_t now) {
  while (*cmd == ' ' || *cmd == '\t') ++cmd;
  size_t length = strlen(cmd);
  while (length && (cmd[length - 1] == ' ' || cmd[length - 1] == '\t')) cmd[--length] = '\0';
  if (!length) return;
  if (strcmp(cmd, "PING") == 0) { queueReply("PONG"); return; }
  if (strcmp(cmd, "GET") == 0) { sendStatus(now); return; }
  if (strcmp(cmd, "LOAD") == 0) { queueReply(loadConfig() ? "OK" : "ERR flash"); return; }
  if (strcmp(cmd, "STREAM ON") == 0 || strcmp(cmd, "STREAM OFF") == 0) {
    streaming = cmd[8] == 'N';
    queueReply("OK");
    return;
  }

  Config config = currentConfig();
  const char *error = nullptr;
  int32_t calibratedSpan = 0;
  if (strncmp(cmd, "SETCUSTOM ", 10) == 0) {
    const int index = pedalIndex(cmd[10]);
    if (index < 0 || cmd[11] != ' ') error = "ERR pedal";
    else error = setPoints(cmd + 12, config.pedals[index]);
  } else if (strncmp(cmd, "SET ", 4) == 0) {
    error = setFields(cmd + 4, config);
  } else if (strncmp(cmd, "CAL0 ", 5) == 0 || strncmp(cmd, "CALMAX ", 7) == 0) {
    const bool maximum = cmd[3] == 'M';
    const unsigned pos = maximum ? 7 : 5;
    const int index = pedalIndex(cmd[pos]);
    if (index < 0 || cmd[pos + 1]) error = "ERR pedal";
    else if (!channels[index]->alive(now)) error = "ERR no signal";
    else if (!maximum) {
      config.pedals[index].zero = channels[index]->filtered;
      config.pedals[index].zeroKnown = true;
    } else {
      calibratedSpan = channels[index]->filtered - config.pedals[index].zero;
      if (calibratedSpan < MinSpan) error = "ERR small span";
      else if (calibratedSpan > MaxSpan) error = "ERR large span";
      else config.pedals[index].span = calibratedSpan;
    }
  } else if (strcmp(cmd, "FORMAT") == 0) {
    config = defaults();
  } else if (strcmp(cmd, "RESET") == 0) {
    const Config initial = defaults();
    for (unsigned i = 0; i < 2; ++i) {
      config.pedals[i].span = initial.pedals[i].span;
      config.pedals[i].deadzone = initial.pedals[i].deadzone;
      config.pedals[i].curve = initial.pedals[i].curve;
    }
  } else if (strcmp(cmd, "SAVE") != 0) {
    error = "ERR unknown cmd";
  }

  if (error) queueReply(error);
  else if (!persistConfig(config)) queueReply("ERR flash");
  else if (calibratedSpan) {
    txLength = snprintf(txLine, sizeof(txLine), "OK span=%ld\n", (long)calibratedSpan);
    txSent = 0;
  } else queueReply("OK");
}

static void serviceCommands(uint32_t now) {
  if (!CompositeSerial.isConnected()) {
    streaming = false;
    cmdLength = 0;
    cmdOverflow = false;
    txSent = txLength = 0;
    for (uint8_t i = 0; i < 64 && CompositeSerial.available(); ++i) CompositeSerial.read();
    return;
  }

  flushReply();
  for (uint8_t i = 0; i < 64 && !txBusy() && CompositeSerial.available(); ++i) {
    const char c = (char)CompositeSerial.read();
    if (c == '\n') {
      if (!cmdOverflow && cmdLength) {
        cmdBuf[cmdLength] = '\0';
        handleCommand(cmdBuf, now);
      }
      cmdLength = 0;
      cmdOverflow = false;
    } else if (c != '\r' && !cmdOverflow) {
      if (cmdLength < sizeof(cmdBuf) - 1 && c != '\0') cmdBuf[cmdLength++] = c;
      else cmdOverflow = true;
    }
  }
  if (streaming && !txBusy() && (now - lastStreamMs >= 100)) {
    lastStreamMs = now;
    txLength = snprintf(txLine, sizeof(txLine),
        "STREAM rawB=%ld axB=%u rawT=%ld axT=%u validB=%u validT=%u zB=%ld zT=%ld\n",
        (long)brake.filtered, (unsigned)brake.axis(now),
        (long)throttle.filtered, (unsigned)throttle.axis(now),
        (unsigned)brake.alive(now), (unsigned)throttle.alive(now),
        (long)brake.zero, (long)throttle.zero);
    txSent = 0;
  }
  flushReply();
}

void setup() {
  enableDebugPorts();

  pinMode(PIN_LED, OUTPUT);
  digitalWrite(PIN_LED, HIGH);

  brake.begin(PIN_BRAKE_DT, PIN_BRAKE_SCK);
  throttle.begin(PIN_THR_DT, PIN_THR_SCK);

  loadConfig();

  USBComposite.setProductId(0x5710);
  USBComposite.setManufacturerString("STM32");
  USBComposite.setProductString("Racing Pedals");
  USBComposite.clear();
  HID.begin(CompositeSerial, HID_JOYSTICK);
  joystick.begin();
  joystick.setManualReportMode(true);
}

void loop() {
  brake.poll();
  throttle.poll();
  const uint32_t now = millis();
  const bool bOk = brake.alive(now);
  const bool tOk = throttle.alive(now);
  reportAxes(brake.axis(now), throttle.axis(now), now);
  serviceCommands(now);

  // индикация
  static uint32_t lastBlink    = 0;
  static uint32_t lastRejectMs = 0;
  static uint32_t prevRejected = 0;
  static bool     ledOn        = false;

  const uint32_t rej = brake.rejected + throttle.rejected;
  if (rej != prevRejected) {
    prevRejected = rej;
    lastRejectMs = now;
  }

  if (!(bOk && tOk)) {
    if (now - lastBlink >= 100) { lastBlink = now; ledOn = !ledOn; }
  } else if (now - lastRejectMs < 2000) {
    ledOn = true;
  } else {
    if (now - lastBlink >= 1000) { lastBlink = now; ledOn = !ledOn; }
  }
  digitalWrite(PIN_LED, ledOn ? LOW : HIGH);

  delay(1);
}
