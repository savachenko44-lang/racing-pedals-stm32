/*
 * ============================================================
 *  ПЕДАЛИ ДЛЯ СИМРЕЙСИНГА
 *  STM32F103C8T6 (Blue Pill) + 2 x HX711, перемычка RATE = 80 Гц
 *
 *  Версия: 1.0
 *
 *  USB HID: X = тормоз, Y = газ.
 *  Характеристика настраивается (мёртвая зона, кривая), разрешение 0..1023.
 *
 *  Настройка с ПК по USB CDC (виртуальный COM-порт): приложение pedals_config.py
 *
 *  Arduino IDE: "Generic STM32F1 series" -> Blue Pill F103C8,
 *  USB support: "HID (USBComposite)" (через STLink/Serial upload).
 * ============================================================
 */

#include <Arduino.h>
#include <USBComposite.h>
#include <EEPROM.h>
#include <wirish_debug.h>   // enableDebugPorts(): не отключать SWD
#include <math.h>

// ---------------- версия прошивки ----------------
static const char FIRMWARE_VERSION[] = "1.0";

// ---------------- пины ----------------
constexpr uint8_t PIN_BRAKE_DT  = PA0;
constexpr uint8_t PIN_BRAKE_SCK = PA1;
constexpr uint8_t PIN_THR_DT    = PA2;
constexpr uint8_t PIN_THR_SCK   = PA3;
constexpr uint8_t PIN_LED       = PC13;   // на Blue Pill горит при LOW

// ---------------- калибровка по умолчанию ----------------
constexpr int32_t BRAKE_SPAN_DEFAULT    = 1500000;
constexpr int32_t THROTTLE_SPAN_DEFAULT = 450000;

// ---------------- параметры ----------------
constexpr int32_t  AXIS_MAX          = 1023;  // 10-битные оси USB HID
constexpr uint32_t SAMPLE_TIMEOUT_MS = 150;   // нет данных -> авария
constexpr uint32_t CALIB_MS          = 3000;  // максимум на калибровку нуля

// ---------------- USB ----------------
USBCompositeSerial CompositeSerial;
USBHID HID;
HIDJoystick joystick(HID);

// ============================================================
//  Один канал HX711
// ============================================================
struct Hx711Pedal {
  uint8_t  dtPin    = 0;
  uint8_t  sckPin   = 0;
  int32_t  span     = 1;
  int32_t  zero     = 0;
  int32_t  filtered = 0;
  uint32_t lastMs   = 0;
  bool     valid    = false;

  uint16_t customY[5] = {0, 256, 512, 768, 1023};   // 5 точек для пользовательской кривой

  int32_t  hist[3]  = {0, 0, 0};   // последние 3 сырых отсчёта
  uint8_t  histN    = 0;
  uint32_t rejected = 0;           // сколько отсчётов забраковано

  uint8_t  deadzone = 0;           // % от хода
  uint8_t  curve    = 0;           // 0=linear,1=progressive,2=smoothstep

  void begin(uint8_t dt, uint8_t sck, int32_t s) {
    dtPin  = dt;
    sckPin = sck;
    span   = s;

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

  bool poll() {
    int32_t raw;
    if (!readRaw(raw)) return false;

    if (raw <= -8000000 || raw >= 8000000) {
      ++rejected;
      return true;
    }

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

    lastMs = millis();
    return true;
  }

  bool alive(uint32_t now) const {
    return valid && (now - lastMs) < SAMPLE_TIMEOUT_MS;
  }

  int32_t axis() const {
    int32_t v = filtered - zero;
    if (v <= 0) return 0;
    int32_t dz = (int32_t)span * (int32_t)deadzone / 100;
    if (dz < 0) dz = 0;
    if (dz >= span) dz = span - 1;
    if (v <= dz) return 0;
    float t = (float)(v - dz) / (float)(span - dz);
    if (t < 0.0f) t = 0.0f;
    if (t > 1.0f) t = 1.0f;
    float out;
    if (curve == 4) {
      // пользовательская кривая: 5 точек, X = 0,0.25,0.5,0.75,1.0
      int idx = (int)(t * 4.0f);
      if (idx > 3) idx = 3;
      if (idx < 0) idx = 0;
      float x0 = idx / 4.0f;
      float x1 = (idx + 1) / 4.0f;
      float y0 = customY[idx] / 1023.0f;
      float y1 = customY[idx + 1] / 1023.0f;
      float frac = (x1 - x0 > 0.0f) ? (t - x0) / (x1 - x0) : 0.0f;
      out = y0 + (y1 - y0) * frac;
      if (out < 0.0f) out = 0.0f;
      if (out > 1.0f) out = 1.0f;
    } else {
      switch (curve) {
        case 1: out = t * t; break;                      // прогрессивная x^2
        case 2: out = sqrtf(t); break;                    // регрессивная sqrt
        case 3: out = t * t * (3.0f - 2.0f * t); break; // S-кривая
        default: out = t; break;                         // линейная
      }
    }
    int32_t res = (int32_t)(out * (float)AXIS_MAX + 0.5f);
    if (res < 0) res = 0;
    if (res > AXIS_MAX) res = AXIS_MAX;
    return res;
  }
};

Hx711Pedal brake;
Hx711Pedal throttle;

// ============================================================
//  Калибровка нуля
// ============================================================
static int32_t medianOf(int32_t *a, uint8_t n) {
  for (uint8_t i = 1; i < n; ++i) {
    const int32_t key = a[i];
    int j = i - 1;
    while (j >= 0 && a[j] > key) {
      a[j + 1] = a[j];
      --j;
    }
    a[j + 1] = key;
  }
  return a[n / 2];
}

bool calibrateZero(Hx711Pedal &p) {
  constexpr uint8_t N = 32;
  int32_t buf[N];
  uint8_t n = 0;
  const uint32_t start = millis();

  while (n < N && (millis() - start) < CALIB_MS) {
    int32_t raw;
    if (p.readRaw(raw)) {
      if (raw > -8000000 && raw < 8000000) buf[n++] = raw;
    } else {
      delay(1);
    }
  }

  if (n < 8) return false;

  p.zero     = medianOf(buf, n);
  p.filtered = p.zero;
  p.valid    = true;
  p.lastMs   = millis();

  p.hist[0] = p.hist[1] = p.hist[2] = p.zero;
  p.histN   = 3;

  return true;
}

// ============================================================
//  Хранение настроек в flash (EEPROM emulation)
// ============================================================
constexpr uint16_t CFG_MAGIC = 0xA55A;

void eepromInit() {
  EEPROM.PageBase0 = 0x800F800;
  EEPROM.PageBase1 = 0x800FC00;
  EEPROM.PageSize  = 0x400;
  uint16_t st = EEPROM.init();
  if (st == EEPROM_NO_VALID_PAGE) {
    EEPROM.format();
  }
}

void loadConfig() {
  uint16_t magic = 0;
  EEPROM.read(0, &magic);
  if (magic != CFG_MAGIC) {
    brake.span = BRAKE_SPAN_DEFAULT;
    throttle.span = THROTTLE_SPAN_DEFAULT;
    brake.deadzone = 0; throttle.deadzone = 0;
    brake.curve = 0; throttle.curve = 0;
    brake.zero = 0; throttle.zero = 0;
    brake.filtered = 0; throttle.filtered = 0;
    return;
  }

  uint16_t lo, hi;
  EEPROM.read(1, &lo); EEPROM.read(2, &hi);
  brake.span = (int32_t)(((uint32_t)hi << 16) | lo);
  EEPROM.read(3, &lo); EEPROM.read(4, &hi);
  throttle.span = (int32_t)(((uint32_t)hi << 16) | lo);

  uint16_t dz;
  EEPROM.read(5, &dz); brake.deadzone = (uint8_t)dz;
  EEPROM.read(6, &dz); throttle.deadzone = (uint8_t)dz;

  uint16_t cv;
  EEPROM.read(7, &cv); brake.curve = (uint8_t)cv;
  EEPROM.read(8, &cv); throttle.curve = (uint8_t)cv;

  EEPROM.read(9, &lo); EEPROM.read(10, &hi);
  brake.zero = (int32_t)(((uint32_t)hi << 16) | lo);
  EEPROM.read(11, &lo); EEPROM.read(12, &hi);
  throttle.zero = (int32_t)(((uint32_t)hi << 16) | lo);

  // пользовательская кривая: 5 точек
  for (uint8_t i = 0; i < 5; ++i) {
    uint16_t v;
    EEPROM.read(13 + i, &v);
    if (v <= 1023) brake.customY[i] = v;
  }
  for (uint8_t i = 0; i < 5; ++i) {
    uint16_t v;
    EEPROM.read(18 + i, &v);
    if (v <= 1023) throttle.customY[i] = v;
  }

  if (brake.span < 1000 || brake.span > 10000000) brake.span = BRAKE_SPAN_DEFAULT;
  if (throttle.span < 1000 || throttle.span > 10000000) throttle.span = THROTTLE_SPAN_DEFAULT;
  if (brake.zero < -10000000 || brake.zero > 10000000) brake.zero = 0;
  if (throttle.zero < -10000000 || throttle.zero > 10000000) throttle.zero = 0;
  if (brake.deadzone > 50) brake.deadzone = 0;
  if (throttle.deadzone > 50) throttle.deadzone = 0;
  if (brake.curve > 4) brake.curve = 0;
  if (throttle.curve > 4) throttle.curve = 0;

  brake.filtered = brake.zero;
  throttle.filtered = throttle.zero;
}

void saveConfig() {
  EEPROM.write(0, CFG_MAGIC);
  EEPROM.write(1, brake.span & 0xFFFF);
  EEPROM.write(2, (brake.span >> 16) & 0xFFFF);
  EEPROM.write(3, throttle.span & 0xFFFF);
  EEPROM.write(4, (throttle.span >> 16) & 0xFFFF);
  EEPROM.write(5, brake.deadzone);
  EEPROM.write(6, throttle.deadzone);
  EEPROM.write(7, brake.curve);
  EEPROM.write(8, throttle.curve);
  EEPROM.write(9, brake.zero & 0xFFFF);
  EEPROM.write(10, (brake.zero >> 16) & 0xFFFF);
  EEPROM.write(11, throttle.zero & 0xFFFF);
  EEPROM.write(12, (throttle.zero >> 16) & 0xFFFF);
  for (uint8_t i = 0; i < 5; ++i) EEPROM.write(13 + i, brake.customY[i]);
  for (uint8_t i = 0; i < 5; ++i) EEPROM.write(18 + i, throttle.customY[i]);
}

// ============================================================
//  Команды по Serial
// ============================================================
String cmdBuf;
bool streaming = false;
uint32_t lastStreamMs = 0;

void sendStatus() {
  CompositeSerial.print("DATA ");
  CompositeSerial.print("zB="); CompositeSerial.print(brake.zero);
  CompositeSerial.print(" sB="); CompositeSerial.print(brake.span);
  CompositeSerial.print(" dB="); CompositeSerial.print(brake.deadzone);
  CompositeSerial.print(" cB="); CompositeSerial.print(brake.curve);
  CompositeSerial.print(" rawB="); CompositeSerial.print(brake.filtered);
  CompositeSerial.print(" axB="); CompositeSerial.print(brake.axis());
  CompositeSerial.print(" rejB="); CompositeSerial.print(brake.rejected);
  CompositeSerial.print(" zT="); CompositeSerial.print(throttle.zero);
  CompositeSerial.print(" sT="); CompositeSerial.print(throttle.span);
  CompositeSerial.print(" dT="); CompositeSerial.print(throttle.deadzone);
  CompositeSerial.print(" cT="); CompositeSerial.print(throttle.curve);
  CompositeSerial.print(" rawT="); CompositeSerial.print(throttle.filtered);
  CompositeSerial.print(" axT="); CompositeSerial.print(throttle.axis());
  CompositeSerial.print(" rejT="); CompositeSerial.print(throttle.rejected);
  CompositeSerial.print(" validB="); CompositeSerial.print(brake.valid ? 1 : 0);
  CompositeSerial.print(" validT="); CompositeSerial.print(throttle.valid ? 1 : 0);
  CompositeSerial.print(" customB=");
  for (uint8_t i = 0; i < 5; ++i) { if (i) CompositeSerial.print(","); CompositeSerial.print(brake.customY[i]); }
  CompositeSerial.print(" customT=");
  for (uint8_t i = 0; i < 5; ++i) { if (i) CompositeSerial.print(","); CompositeSerial.print(throttle.customY[i]); }
  CompositeSerial.println();
}

Hx711Pedal* pedalByChar(char c) {
  if (c == 'B' || c == 'b') return &brake;
  return &throttle;
}

void handleCommand(String cmd) {
  cmd.trim();
  if (cmd.length() == 0) return;

  if (cmd == "PING") {
    CompositeSerial.println("PONG");
    return;
  }
  if (cmd == "GET") {
    sendStatus();
    return;
  }
  if (cmd.startsWith("CAL0")) {
    char c = cmd.charAt(cmd.length() - 1);
    Hx711Pedal *p = pedalByChar(c);
    p->zero = p->filtered;
    p->valid = true;
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }
  if (cmd.startsWith("CALMAX")) {
    char c = cmd.charAt(cmd.length() - 1);
    Hx711Pedal *p = pedalByChar(c);
    int32_t span = p->filtered - p->zero;
    if (span < 1000) {
      CompositeSerial.println("ERR small span");
      return;
    }
    p->span = span;
    saveConfig();
    CompositeSerial.print("OK span=");
    CompositeSerial.println(span);
    return;
  }
  if (cmd == "SAVE") {
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }
  if (cmd == "LOAD") {
    loadConfig();
    CompositeSerial.println("OK");
    return;
  }
  if (cmd == "FORMAT") {
    EEPROM.format();
    brake.span = BRAKE_SPAN_DEFAULT;
    throttle.span = THROTTLE_SPAN_DEFAULT;
    brake.deadzone = 0; throttle.deadzone = 0;
    brake.curve = 0; throttle.curve = 0;
    brake.zero = 0; throttle.zero = 0;
    for (uint8_t i = 0; i < 5; ++i) { brake.customY[i] = (uint16_t)(i * 256); throttle.customY[i] = (uint16_t)(i * 256); }
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }

  if (cmd == "RESET") {
    brake.span = BRAKE_SPAN_DEFAULT;
    throttle.span = THROTTLE_SPAN_DEFAULT;
    brake.deadzone = 0; throttle.deadzone = 0;
    brake.curve = 0; throttle.curve = 0;
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }
  if (cmd.startsWith("SETCUSTOM")) {
    // формат: SETCUSTOM B 0,100,300,700,1023
    char c = cmd.charAt(10);
    Hx711Pedal *p = pedalByChar(c);
    int idx = cmd.indexOf(' ', 11);
    if (idx < 0) { CompositeSerial.println("ERR"); return; }
    String vals = cmd.substring(idx + 1);
    int start = 0;
    uint8_t i = 0;
    while (i < 5 && start < (int)vals.length()) {
      int comma = vals.indexOf(',', start);
      if (comma < 0) comma = vals.length();
      int v = vals.substring(start, comma).toInt();
      if (v < 0) v = 0;
      if (v > 1023) v = 1023;
      p->customY[i] = (uint16_t)v;
      ++i;
      start = comma + 1;
    }
    if (i < 5) { CompositeSerial.println("ERR count"); return; }
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }

  if (cmd == "STREAM ON") {
    streaming = true;
    CompositeSerial.println("OK");
    return;
  }
  if (cmd == "STREAM OFF") {
    streaming = false;
    CompositeSerial.println("OK");
    return;
  }
  if (cmd.startsWith("SET")) {
    // парсим токены key=value
    int idx = 4;
    while (idx < (int)cmd.length()) {
      while (idx < (int)cmd.length() && cmd.charAt(idx) == ' ') idx++;
      if (idx >= (int)cmd.length()) break;
      int eq = cmd.indexOf('=', idx);
      if (eq < 0) break;
      String key = cmd.substring(idx, eq);
      int sp = cmd.indexOf(' ', eq);
      if (sp < 0) sp = cmd.length();
      String val = cmd.substring(eq + 1, sp);
      int v = val.toInt();

      if (key == "dzB") brake.deadzone = (uint8_t)constrain(v, 0, 50);
      else if (key == "dzT") throttle.deadzone = (uint8_t)constrain(v, 0, 50);
      else if (key == "curveB") brake.curve = (uint8_t)constrain(v, 0, 4);
      else if (key == "curveT") throttle.curve = (uint8_t)constrain(v, 0, 4);
      else if (key == "spanB" && v > 1000) brake.span = v;
      else if (key == "spanT" && v > 1000) throttle.span = v;

      idx = sp;
    }
    saveConfig();
    CompositeSerial.println("OK");
    return;
  }

  CompositeSerial.println("ERR unknown cmd");
}

void setup() {
  enableDebugPorts();

  pinMode(PIN_LED, OUTPUT);
  digitalWrite(PIN_LED, HIGH);

  brake.begin(PIN_BRAKE_DT, PIN_BRAKE_SCK, BRAKE_SPAN_DEFAULT);
  throttle.begin(PIN_THR_DT, PIN_THR_SCK, THROTTLE_SPAN_DEFAULT);

  eepromInit();
  loadConfig();

  USBComposite.setProductId(0x5710);
  USBComposite.setManufacturerString("STM32");
  USBComposite.setProductString("Racing Pedals");
  USBComposite.clear();
  HID.begin(CompositeSerial, HID_JOYSTICK);
  for (uint16_t i = 0; i < 1000 && !USBComposite; ++i) delay(1);
  joystick.begin();
  joystick.X(0);
  joystick.Y(0);

  delay(400);

  const bool okB = calibrateZero(brake);
  const bool okT = calibrateZero(throttle);

  if (okB && okT) {
    for (uint8_t i = 0; i < 3; ++i) {
      digitalWrite(PIN_LED, LOW);  delay(120);
      digitalWrite(PIN_LED, HIGH); delay(120);
    }
  } else {
    for (uint8_t i = 0; i < 10; ++i) {
      digitalWrite(PIN_LED, LOW);  delay(60);
      digitalWrite(PIN_LED, HIGH); delay(60);
    }
  }
}

void loop() {
  brake.poll();
  throttle.poll();

  // команды
  while (CompositeSerial.available()) {
    char c = (char)CompositeSerial.read();
    if (c == '\n') {
      handleCommand(cmdBuf);
      cmdBuf = "";
    } else if (c != '\r') {
      cmdBuf += c;
    }
  }

  const uint32_t now = millis();
  const bool bOk = brake.alive(now);
  const bool tOk = throttle.alive(now);

  joystick.X(bOk ? brake.axis()    : 0);
  joystick.Y(tOk ? throttle.axis() : 0);

  // стриминг
  if (streaming && (now - lastStreamMs >= 100)) {
    lastStreamMs = now;
    CompositeSerial.print("STREAM ");
    CompositeSerial.print("rawB="); CompositeSerial.print(brake.filtered);
    CompositeSerial.print(" axB="); CompositeSerial.print(brake.axis());
    CompositeSerial.print(" rawT="); CompositeSerial.print(throttle.filtered);
    CompositeSerial.print(" axT="); CompositeSerial.print(throttle.axis());
    CompositeSerial.println();
  }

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
