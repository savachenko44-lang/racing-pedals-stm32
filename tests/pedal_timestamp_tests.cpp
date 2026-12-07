// Compile with -I tests/firmware_stubs. Exercise the real sketch, including
// loop(), command parsing, the CDC arbiter and the call into the HID sender.
#include "../pedals_stm32f103_hx711.ino"

extern "C" const uint32_t _lm_rom_img_cfgp = 0;

constexpr int32_t BrakeRaw = 50000;
constexpr int32_t ThrottleRaw = 100000;

static void initPedal(Hx711Pedal &pedal, uint8_t channel, int32_t raw, uint32_t lastMs) {
  pedal = Hx711Pedal();
  static_cast<PedalConfig &>(pedal) = defaults().pedals[channel];
  pedal.calChannel = channel;
  pedal.zero = 0;
  pedal.span = 100000;
  pedal.deadzone = 0;
  pedal.curve = 0;
  pedal.zeroKnown = true;
  assert(pedal.applySample(raw, lastMs));
}

static void startScenario(uint32_t now, uint32_t lastMs) {
  arduino_mock::millisValue = now;
  arduino_mock::digitalReadSetSingle(HIGH);
  CompositeSerial.connected = USBComposite.ready = false;
  brake = Hx711Pedal();
  throttle = Hx711Pedal();
  loop();  // Reset the sketch's HID cache and CDC state on disconnect.
  initPedal(brake, PedalDiag::ChannelBrake, BrakeRaw, lastMs);
  initPedal(throttle, PedalDiag::ChannelThrottle, ThrottleRaw, lastMs);
  CompositeSerial.connected = USBComposite.ready = true;
  streaming = true;
  lastStreamMs = now - 100;
  cdcOutput.clear();
  sentAxisReports = 0;
  sendReturnOverride = -1;
}

static void queueSamples(bool brakeReady, bool throttleReady) {
  uint8_t values[52];
  unsigned count = 0;
  const bool ready[] = {brakeReady, throttleReady};
  const int32_t raw[] = {BrakeRaw, ThrottleRaw};
  for (unsigned channel = 0; channel < 2; ++channel) {
    values[count++] = ready[channel] ? LOW : HIGH;
    if (!ready[channel]) continue;
    for (int bit = 23; bit >= 0; --bit)
      values[count++] = (raw[channel] & (1L << bit)) ? HIGH : LOW;
    values[count++] = HIGH;
  }
  arduino_mock::digitalReadSetQueue(values, static_cast<uint8_t>(count));
}

static void queueSamplesRaw(int32_t rawB, int32_t rawT, bool brakeReady, bool throttleReady) {
  uint8_t values[52];
  unsigned count = 0;
  const bool ready[] = {brakeReady, throttleReady};
  const int32_t raw[] = {rawB, rawT};
  for (unsigned channel = 0; channel < 2; ++channel) {
    values[count++] = ready[channel] ? LOW : HIGH;
    if (!ready[channel]) continue;
    for (int bit = 23; bit >= 0; --bit)
      values[count++] = (raw[channel] & (1L << bit)) ? HIGH : LOW;
    values[count++] = HIGH;
  }
  arduino_mock::digitalReadSetQueue(values, static_cast<uint8_t>(count));
}

static void drainCdc() {
  for (unsigned packet = 0; tx.busy() && packet < 10; ++packet)
    tx.flush(cdcSink);
  assert(!tx.busy());
}

static bool checkTelemetry(const char *kind, unsigned x, unsigned y, bool validB, bool validT) {
  drainCdc();
  const size_t start = cdcOutput.find(kind);
  const std::string line = start == std::string::npos
      ? "" : cdcOutput.substr(start, cdcOutput.find('\n', start) - start);
  const unsigned expected[] = {x, y, validB, validT};
  const char *keys[] = {"axB", "axT", "validB", "validT"};
  bool ok = !line.empty();
  for (unsigned i = 0; i < 4; ++i) {
    if (line.find(std::string(" ") + keys[i] + "=" + std::to_string(expected[i]) + " ")
        == std::string::npos) ok = false;
  }
  if (!ok) std::printf("  %s expected axes %u/%u valid %u/%u: %s\n",
                       kind, x, y, unsigned(validB), unsigned(validT), cdcOutput.c_str());
  return ok;
}

static unsigned millisReads;
static unsigned tickOnRead;

static void tickOnPoll() {
  if (++millisReads == tickOnRead) ++arduino_mock::millisValue;
}

static bool testTick(const char *name, uint32_t now, unsigned pollRead,
                     bool brakeReady, bool throttleReady) {
  startScenario(now, now - 10);
  diagLog.setEnabled(true);
  queueSamples(brakeReady, throttleReady);
  millisReads = 0;
  tickOnRead = pollRead;  // 1 = early loop, 2 = brake.poll, 3 = throttle.poll.
  arduino_mock::beforeMillisRead = tickOnPoll;
  loop();
  arduino_mock::beforeMillisRead = nullptr;

  assert(brake.lastMs == (brakeReady ? now + (pollRead == 2) : now - 10));
  assert(throttle.lastMs == (throttleReady ? now + 1 : now - 10));
  assert(brake.valid && throttle.valid && !brake.statV2I && !throttle.statV2I);
  assert(diagLog.seq[0] == unsigned(brakeReady) && diagLog.seq[1] == unsigned(throttleReady));
  const bool hidOk = sentAxisReports == 1 && sentAxes.x == 32768 && sentAxes.y == 65535;
  if (!hidOk) std::printf("  HID expected 32768/65535; got %u/%u\n",
                          unsigned(sentAxes.x), unsigned(sentAxes.y));
  const bool streamOk = checkTelemetry("STREAM ", 32768, 65535, true, true);

  cdcOutput.clear();
  CompositeSerial.input = "GET\n";
  loop();
  const bool getOk = checkTelemetry("DATA ", 32768, 65535, true, true);
  const bool ok = hidOk && streamOk && getOk;
  std::printf("%s: %s\n", name, ok ? "PASS" : "FAIL");
  return ok;
}

static void testTimeoutAndRecovery() {
  const uint32_t sampleMs = UINT32_MAX - 99;
  startScenario(49, sampleMs);  // Age 149 ms across wrap for both channels.
  loop();
  assert(brake.valid && throttle.valid && sentAxes.x == 32768 && sentAxes.y == 65535);
  assert(checkTelemetry("STREAM ", 32768, 65535, true, true));

  arduino_mock::millisValue = 50;  // Age 150 ms for gas; brake gets a new sample.
  queueSamples(true, false);
  CompositeSerial.input = "GET\n";
  cdcOutput.clear();
  loop();
  assert(brake.valid && !throttle.valid && throttle.statV2I == 1);
  assert(sentAxisReports == 2 && sentAxes.x == 32768 && sentAxes.y == 0);
  assert(checkTelemetry("DATA ", 32768, 0, true, false));

  arduino_mock::millisValue = 51;
  queueSamples(false, true);
  lastStreamMs = 51u - 100;
  cdcOutput.clear();
  loop();
  assert(brake.valid && throttle.valid && throttle.statV2I == 1);
  assert(sentAxisReports == 3 && sentAxes.x == 32768 && sentAxes.y == 65535);
  assert(checkTelemetry("STREAM ", 32768, 65535, true, true));
  puts("149/150 ms across wrap, real HID zero and recovery: PASS");
}

static bool testCdcDelay(bool get) {
  const uint32_t now = get ? 12000 : 10000;
  startScenario(now - 100, now - 149);
  arduino_mock::millisValue = now;
  const uint8_t ledBefore = arduino_mock::lastDigitalWriteValue;
  queueReply("PONG");
  nextCdcWriteDelayMs = 1;
  if (get) CompositeSerial.input = "GET\n";
  loop();  // First CDC flush crosses 150 ms after the HID snapshot.
  assert(sentAxes.x == 32768 && sentAxes.y == 65535);
  const bool cdcOk = checkTelemetry(get ? "DATA " : "STREAM ", 0, 0, false, false);
  const bool ledOk = arduino_mock::lastDigitalWriteValue != ledBefore;
  assert(arduino_mock::lastDigitalWritePin == PIN_LED);
  const bool ok = cdcOk && ledOk;
  std::printf("CDC delay before %s: %s (LED %s)\n", get ? "GET" : "STREAM",
              ok ? "PASS" : "FAIL", ledOk ? "PASS" : "FAIL");
  return ok;
}

// E10.1: проверка формирования 5-байтового HID-отчёта (порядок байтов, размер).
// Независимый разбор элемента HID Logical Maximum: 0x27 + 4 байта LE.
// Знаковое int32 значение должно быть +65535 (старый 0x26 FF FF давал -1).
static bool checkLogicalMaximumItem() {
  const uint8_t *d = kPedalHidDescriptor;
  const size_t n = sizeof(kPedalHidDescriptor);
  bool minOk = false, maxOk = false, oldEncoding = false;
  for (size_t j = 0; j + 1 < n; ++j)
    if (d[j] == 0x15 && d[j + 1] == 0x00) minOk = true;
  for (size_t j = 0; j + 2 < n; ++j)
    if (d[j] == 0x26 && d[j + 1] == 0xFF && d[j + 2] == 0xFF) oldEncoding = true;
  for (size_t i = 0; i + 4 < n; ++i) {
    if (d[i] != 0x27) continue;
    int32_t v = (int32_t)((uint32_t)d[i + 1] | ((uint32_t)d[i + 2] << 8) |
                          ((uint32_t)d[i + 3] << 16) | ((uint32_t)d[i + 4] << 24));
    if (v == 65535) maxOk = true;
  }
  if (!minOk || !maxOk || oldEncoding) {
    std::printf("Logical Maximum item: minOk=%d maxOk=%d oldEncoding=%d\n",
                (int)minOk, (int)maxOk, (int)oldEncoding);
    return false;
  }
  return true;
}

static bool testHidReportBytes() {
  // E10.4: дескриптор 26 байт (0x27 FF FF 00 00 вместо 0x26 FF FF).
  if (sizeof(kPedalHidDescriptor) != 26) {
    std::printf("HID descriptor length expected 26, got %u\n",
                static_cast<unsigned>(sizeof(kPedalHidDescriptor)));
    return false;
  }
  if (!checkLogicalMaximumItem()) return false;
  const uint16_t values[] = {0, 1, 1023, 1024, 32767, 32768, 65534, 65535};
  bool ok = true;
  for (unsigned i = 0; i < sizeof(values) / sizeof(values[0]); ++i) {
    const uint16_t v = values[i];
    uint8_t r[5];
    makePedalReport(v, v, r);
    if (r[0] != 20 || r[1] != (uint8_t)(v & 0xFF) || r[2] != (uint8_t)(v >> 8) ||
        r[3] != (uint8_t)(v & 0xFF) || r[4] != (uint8_t)(v >> 8)) ok = false;
    // Обе оси различаются: X = 65535 - v, Y = v.
    const uint16_t x = (uint16_t)(65535 - v);
    uint8_t r2[5];
    makePedalReport(x, v, r2);
    if (r2[0] != 20 || r2[1] != (uint8_t)(x & 0xFF) || r2[2] != (uint8_t)(x >> 8) ||
        r2[3] != (uint8_t)(v & 0xFF) || r2[4] != (uint8_t)(v >> 8)) ok = false;
  }
  std::printf("HID 5-byte report (0,1,1023,1024,32767,32768,65534,65535) both axes: %s\n",
              ok ? "PASS" : "FAIL");
  return ok;
}

// E10.1: занятый endpoint — отчёт откладывается без блокировки; первый отчёт
// отправляется после освобождения; состояние не обновляется до принятия.
static bool testBusyEndpointDefers() {
  startScenario(1000, 990);
  usbRegisters.EP[0] = 0x30;  // endpoint занят (не NAK)
  loop();
  if (sentAxisReports != 0) {
    std::printf("  busy endpoint: expected 0 reports, got %u\n", sentAxisReports);
    return false;
  }
  usbRegisters.EP[0] = 0x20;  // endpoint свободен (NAK)
  loop();
  bool ok = sentAxisReports == 1 && sentAxes.x == 32768 && sentAxes.y == 65535;
  // После 500 мс без изменений и занятом endpoint — повтор отложен.
  arduino_mock::millisValue += 600;
  usbRegisters.EP[0] = 0x30;
  loop();
  if (sentAxisReports != 1) ok = false;
  usbRegisters.EP[0] = 0x20;
  loop();
  if (sentAxisReports != 2) ok = false;
  std::printf("Busy endpoint defers without blocking, first report sent: %s\n",
              ok ? "PASS" : "FAIL");
  return ok;
}

// E10.1: первый HID-отчёт после переподключения USB при X=Y=65535.
static bool testReconnectFirstReportMax() {
  startScenario(1000, 990);  // первый отчёт 32768/65535
  CompositeSerial.connected = USBComposite.ready = false;
  loop();  // сброс hasLast
  CompositeSerial.connected = USBComposite.ready = true;
  brake = Hx711Pedal();
  throttle = Hx711Pedal();
  initPedal(brake, PedalDiag::ChannelBrake, 100000, 990);
  initPedal(throttle, PedalDiag::ChannelThrottle, 100000, 990);
  streaming = true;
  lastStreamMs = 1000 - 100;
  cdcOutput.clear();
  sentAxisReports = 0;
  queueSamplesRaw(100000, 100000, true, true);
  loop();
  const bool ok = sentAxisReports == 1 && sentAxes.x == 65535 && sentAxes.y == 65535;
  std::printf("First HID report after USB reconnect at X=Y=65535: %s\n", ok ? "PASS" : "FAIL");
  return ok;
}

// E10.1: возврат 0/частичной длины из usb_generic_send_from_buffer не обновляет
// кэш последнего отчёта; отправка повторяется после освобождения.
static bool testSendReturnValues() {
  startScenario(2000, 1990);
  loop();  // штатная отправка 32768/65535
  if (sentAxisReports != 1) return false;
  arduino_mock::millisValue = 2600;  // >500 мс, отправка разрешена
  brake = Hx711Pedal();
  initPedal(brake, PedalDiag::ChannelBrake, 100000, 2590);  // X -> 65535
  queueSamplesRaw(100000, 100000, true, true);
  sendReturnOverride = 3;  // частичная длина
  loop();
  bool ok = sentAxisReports == 1;
  sendReturnOverride = 0;  // ноль
  loop();
  ok = ok && sentAxisReports == 1;
  sendReturnOverride = -1;  // штатно
  loop();
  ok = ok && sentAxisReports == 2 && sentAxes.x == 65535 && sentAxes.y == 65535;
  std::printf("usb_generic_send_from_buffer 0/partial keeps cache until full accept: %s\n",
              ok ? "PASS" : "FAIL");
  return ok;
}

int main() {
  bool ok = true;
  if (!testHidReportBytes()) ok = false;
  if (!testBusyEndpointDefers()) ok = false;
  if (!testReconnectFirstReportMax()) ok = false;
  if (!testSendReturnValues()) ok = false;
  if (!testTick("Tick before brake.poll / brake only", 1000, 2, true, false)) ok = false;
  if (!testTick("Tick between polls / throttle only", 1000, 3, false, true)) ok = false;
  if (!testTick("Tick before brake.poll / both", 1000, 2, true, true)) ok = false;
  if (!testTick("Tick between polls / both, through zero", UINT32_MAX, 3, true, true)) ok = false;
  testTimeoutAndRecovery();
  if (!testCdcDelay(false)) ok = false;
  if (!testCdcDelay(true)) ok = false;
  return ok ? 0 : 1;
}
