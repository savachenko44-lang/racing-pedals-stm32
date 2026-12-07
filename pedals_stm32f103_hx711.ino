/*
 * ============================================================
 *  ПЕДАЛИ ДЛЯ СИМРЕЙСИНГА
 *  STM32F103C8T6 (Blue Pill) + 2 x HX711, перемычка RATE = 80 Гц
 *
 *  Версия: 2.0.0 (протокол 2.0.0, HID 0..65535)
 *
 *  USB HID: X = тормоз, Y = газ.
 *  Характеристика настраивается (мёртвая зона, кривая), разрешение 0..65535.
 *
 *  Настройка с ПК по USB CDC (виртуальный COM-порт): Racing Pedals 2.0.0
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
#include <algorithm>
#include "pedal_curve.h"
#include "pedal_protocol.h"

// E10: forward-декларация для автогенерации прототипов Arduino (pointsCsv
// использует Hx711Pedal в сигнатуре до включения pedal_hx711.h).
struct Hx711Pedal;

// ---------------- версия прошивки ----------------
static const char FIRMWARE_VERSION[] = "2.0.0";
using namespace PedalStorage;

// ---------------- пины ----------------
constexpr uint8_t PIN_BRAKE_DT  = PB8;   // E9.5: 5V-толерантный (FT) вход DT
constexpr uint8_t PIN_BRAKE_SCK = PA1;
constexpr uint8_t PIN_THR_DT    = PB9;   // E9.5: 5V-толерантный (FT) вход DT
constexpr uint8_t PIN_THR_SCK   = PA3;
constexpr uint8_t PIN_LED       = PC13;   // на Blue Pill горит при LOW

// ---------------- USB ----------------
USBCompositeSerial CompositeSerial;
USBHID HID;

// E10: собственный 16-битный HID-дескриптор (две оси X/Y, Report ID 20,
// Logical Maximum 65535, Report Size 16). USBComposite 0.99 используется без
// модификаций; стандартный HIDJoystick (10 бит, зажим 1023) не применяется.
static const uint8_t kPedalReportId = 20;
static const uint8_t kPedalHidDescriptor[] = {
  0x05, 0x01,              // Usage Page (Generic Desktop)
  0x09, 0x04,              // Usage (Joystick)
  0xA1, 0x01,              // Collection (Application)
  0x85, kPedalReportId,    //   Report ID (20)
  0x15, 0x00,              //   Logical Minimum (0)
  0x27, 0xFF, 0xFF, 0x00, 0x00, //   Logical Maximum (65535, 4 байта, знаковое +65535)
  0x75, 0x10,              //   Report Size (16)
  0x95, 0x02,              //   Report Count (2)
  0x09, 0x30,              //   Usage (X)
  0x09, 0x31,              //   Usage (Y)
  0x81, 0x02,              //   Input (Data,Var,Abs)
  0xC0                     // End Collection
};

// 5-байтовый отчёт: reportID + X(uint16 LE) + Y(uint16 LE).
static void makePedalReport(uint16_t x, uint16_t y, uint8_t *out) {
  out[0] = kPedalReportId;
  out[1] = (uint8_t)(x & 0xFF);
  out[2] = (uint8_t)(x >> 8);
  out[3] = (uint8_t)(y & 0xFF);
  out[4] = (uint8_t)(y >> 8);
}

class PedalJoystick : public HIDJoystick {
public:
  explicit PedalJoystick(USBHID &hid) : HIDJoystick(hid) {}

  // Возвращает фактически принятый объём (0, если endpoint занят).
  unsigned sendAxes(USBEndpointInfo &endpoint, uint16_t x, uint16_t y) {
    uint8_t report[5];
    makePedalReport(x, y, report);
    // Прямая отправка без ZLP: буферизованный отправитель библиотеки
    // добавлял бы пустой пакет и "съедал" следующий HID-опрос.
    return usb_generic_send_from_buffer(&endpoint, report, sizeof(report));
  }
};

PedalJoystick joystick(HID);

// ============================================================
//  Один канал HX711
// ============================================================
#include "pedal_hx711.h"

Hx711Pedal brake;
Hx711Pedal throttle;
// E3: диагностическая телеметрия. По умолчанию выключена.
PedalDiag::Log diagLog;

// E9.2 (H5): причина загрузки выводится пассивно строкой CFG <reason>.
// Доступна при подключении Diagnostics после старта и повторно при DIAG ON.
static char gCfgLine[32] = "CFG Empty";
static bool gCfgPending = false;
static void queueCfg(const char *reason) {
  snprintf(gCfgLine, sizeof(gCfgLine), "CFG %s", reason);
  gCfgPending = true;
}

static bool usbTxReady(uint8_t endpoint) {
  // USBComposite's send routines spin while a previous packet (or its
  // zero-length flush) is in flight. Leave it to the next loop instead.
  return USBComposite.isReady() &&
         (USB_BASE->EP[endpoint] & (USB_EP_STAT_TX | USB_EP_CTR_TX)) == USB_EP_STAT_TX_NAK;
}

static void reportAxes(uint16_t x, uint16_t y, uint32_t now) {
  static uint16_t lastX = 0, lastY = 0;
  static uint32_t lastSendMs = 0;
  static bool hasLast = false;
  if (!USBComposite.isReady()) {
    hasLast = false;   // E10: после переподключения первый отчёт обязателен
    return;
  }
  if (hasLast && x == lastX && y == lastY && now - lastSendMs < 500) return;
  USBEndpointInfo &endpoint = usbHIDPart.endpoints[0];
  if (!usbTxReady(endpoint.address)) return;
  // E10: обновляем состояние только после принятия полного 5-байтового отчёта.
  if (joystick.sendAxes(endpoint, x, y) != 5) return;
  lastX = x;
  lastY = y;
  lastSendMs = now;
  hasLast = true;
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

// R1: применить только одну педаль; соседняя effective-пара (включая её
// hist/valid) не затрагивается.
static void applyPedalConfig(unsigned channel, const PedalConfig &pedalConfig) {
  Hx711Pedal &pedal = *channels[channel];
  static_cast<PedalConfig &>(pedal) = pedalConfig;
  if (!pedal.zeroKnown) pedal.startZero();
}

using PedalCal::calTx;

// ============================================================
//  E14.2 (§2.1–2.6): ревизия эффективной конфигурации, классифицированная
//  запись Flash и разрешение неопределённого исхода (§2.5).
// ============================================================
static void startAutoZeroOnce(const Config &config, uint32_t now);

static bool flashUnknown = false;
static uint32_t configRev = 1;
static bool revSnapshotValid = false;
static PedalConfig revSnapshot[2];

static bool pedalConfigEqual(const PedalConfig &a, const PedalConfig &b) {
  // R5: maxKnown — provenance-признак Flash, не effective-координата: rev не двигает.
  if (a.span != b.span || a.zero != b.zero || a.zeroKnown != b.zeroKnown ||
      a.deadzone != b.deadzone || a.curve != b.curve)
    return false;
  for (unsigned i = 0; i < PointCount; ++i)
    if (a.points[i] != b.points[i]) return false;
  return true;
}

static void syncConfigRev() {
  const Config now = currentConfig();
  if (!revSnapshotValid) {
    revSnapshot[0] = now.pedals[0];
    revSnapshot[1] = now.pedals[1];
    revSnapshotValid = true;
    return;
  }
  if (!pedalConfigEqual(now.pedals[0], revSnapshot[0]) ||
      !pedalConfigEqual(now.pedals[1], revSnapshot[1])) {
    ++configRev;
    if (configRev == 0) ++configRev;  // 0 не используем как «нет ревизии» в DATA
    revSnapshot[0] = now.pedals[0];
    revSnapshot[1] = now.pedals[1];
  }
}

// R5: rev запрашивается кадром в момент его вычисления (после applySample).
static uint32_t syncRevNow() {
  syncConfigRev();
  return configRev;
}

enum PendingKind : uint8_t {
  PendingNone = 0,
  PendingCalSave = 1,
  PendingNonCal = 2,
  PendingFormat = 3
};
struct PendingApply {
  bool active = false;
  PendingKind kind = PendingNone;
  uint8_t spanMask = 3;  // R1/M3: биты B/T, чей span фактически затронут операцией
  Config preparedSaved = defaults();
  Config preparedEffective = defaults();
};
static PendingApply pendingApply;

static bool configRangesValid(const Config &config) {
  return rangeValid(config.pedals[0].zero, config.pedals[0].span) &&
         rangeValid(config.pedals[1].zero, config.pedals[1].span);
}

#if defined(E14_2_TEST_FLASH_HOOK)
// E14.2 (§3 шаг 1): точка Flash-модели для хост-тестов реального persist-пути
// без аппаратных адресов. mode: 0=saveClassified (возврат 1/0/<0 как
// Verified/VerifiedOld/Unknown), 1=load (возврат LoadReason, config заполнен),
// 2=resolvePending (1 — разрешено, isNew выставлен), 3=hasPendingUnknown (1/0).
static int (*e14FlashHook)(int mode, const Config &config, Config &loaded,
                           uint16_t &provenGeneration, bool &isNew) = nullptr;
#endif
static Journal<ConfigFlash>::SaveOutcome journalSaveClassified(const Config &config) {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    uint16_t proven = 0;
    Config ignored;
    bool ignoredNew = false;
    const int rc = e14FlashHook(0, config, ignored, proven, ignoredNew);
    return rc > 0 ? Journal<ConfigFlash>::SaveVerified
           : rc == 0 ? Journal<ConfigFlash>::SaveVerifiedOld
                     : Journal<ConfigFlash>::SaveUnknown;
  }
#endif
  FLASH_Unlock();
  uint16_t proven = 0;
  const Journal<ConfigFlash>::SaveOutcome outcome = journal.saveClassified(config, proven);
  FLASH_Lock();
  return outcome;
}

static bool journalHasPendingUnknown() {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    uint16_t proven = 0;
    Config ignored;
    bool ignoredNew = false;
    return e14FlashHook(3, ignored, ignored, proven, ignoredNew) != 0;
  }
#endif
  return journal.hasPendingUnknown();
}

// R2: proven-состояние возвращается классификатором (слова), без третьего чтения.
// M3 (reaudit): доказанное ОТСУТСТВИЕ записи (proven-слова все 0xFFFF) — отдельное
// состояние, а не «загружены defaults как запись»: LOAD обязан сохранить saved=0.
static bool resolveNoRecord = false;
static LoadReason journalLoadVerifiedChecked(Config &config, bool &ambiguous);
static bool journalResolvePending(bool &isNew, uint16_t &provenGeneration, Config &provenConfig) {
  resolveNoRecord = false;
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    Config ignored;
    const int rc = e14FlashHook(2, ignored, provenConfig, provenGeneration, isNew);
    if (rc == 2) { resolveNoRecord = true; provenConfig = defaults(); }
    else if (rc == 1 && provenGeneration == 0) {
      // M7 (final audit): адаптер без сигнала rc=2 неотличим по gen=0+defaults
      // от реальной записи defaults gen=0. Точное различение — пробник mode5
      // (loadVerified): LoadEmpty = отсутствие, LoadLoaded = существующая запись.
      const Config def = defaults();
      bool isDefaults = true;
      for (unsigned i = 0; i < 2; ++i) {
        const PedalConfig &a = provenConfig.pedals[i];
        const PedalConfig &b = def.pedals[i];
        if (a.zero != b.zero || a.span != b.span || a.deadzone != b.deadzone || a.curve != b.curve ||
            a.zeroKnown != b.zeroKnown || a.maxKnown != b.maxKnown) isDefaults = false;
        for (unsigned j = 0; j < PointCount; ++j)
          if (a.points[j] != b.points[j]) isDefaults = false;
      }
      if (isDefaults) {
        Config scratch;
        bool amb = false;
        const LoadReason probe = journalLoadVerifiedChecked(scratch, amb);
        // Существующая запись defaults gen=0 читается как LoadLoaded; всё прочее
        // (Empty/Corrupted с torn-слотом) при доказанном resolve — отсутствие.
        resolveNoRecord = (probe != LoadLoaded);
        if (probe == LoadLoaded) provenConfig = scratch;
      }
    }
    return rc != 0;
  }
#endif
  uint16_t words[RecordWords];
  if (!journal.resolvePending(isNew, provenGeneration, words)) return false;
  bool allErased = true;
  for (unsigned i = 0; i < RecordWords; ++i)
    if (words[i] != 0xFFFF) allErased = false;
  resolveNoRecord = allErased;
  if (!decode(words, provenConfig)) provenConfig = defaults();
  return true;
}

static bool journalResolvePending(bool &isNew, uint16_t &provenGeneration) {
  Config ignored;
  return journalResolvePending(isNew, provenGeneration, ignored);
}

static uint16_t journalGenerationValue() {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    uint16_t proven = 0;
    Config ignored;
    bool ignoredNew = false;
    e14FlashHook(4, ignored, ignored, proven, ignoredNew);
    return proven;
  }
#endif
  return journal.generationValue();
}

static bool flashAvailableChecked() {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) return true;  // хост-модель не имеет аппаратного адреса конца образа
#endif
  return ConfigFlash::available();
}

static LoadReason journalLoadVerifiedChecked(Config &config, bool &ambiguous) {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    uint16_t proven = 0;
    const int rc = e14FlashHook(5, config, config, proven, ambiguous);
    return static_cast<LoadReason>(rc);
  }
#endif
  return journal.loadVerified(config, ambiguous);
}

static LoadReason journalLoadConfig(Config &config) {
#if defined(E14_2_TEST_FLASH_HOOK)
  if (e14FlashHook) {
    uint16_t proven = 0;
    bool ignoredNew = false;
    Config ignored;
    return static_cast<LoadReason>(e14FlashHook(1, ignored, config, proven, ignoredNew));
  }
#endif
  return journal.load(config);
}

// Writer транзакции калибровки: 1 — доказано, 0 — доказанный отказ, <0 —
// неопределённый исход. Saved-снимок продвигает calTx.save() только при 1.
static int persistForCal(const Config &full) {
  if (flashUnknown) return -1;
  if (!flashAvailableChecked()) return 0;
  if (!configRangesValid(full)) return 0;
  const Journal<ConfigFlash>::SaveOutcome outcome = journalSaveClassified(full);
  if (outcome == Journal<ConfigFlash>::SaveVerified) {
    flashUnknown = false;
    pendingApply = PendingApply();
    return 1;
  }
  if (outcome == Journal<ConfigFlash>::SaveVerifiedOld) return 0;
  flashUnknown = true;
  pendingApply.active = true;
  pendingApply.kind = PendingCalSave;
  pendingApply.preparedSaved = full;
  pendingApply.preparedEffective = currentConfig();
  return -1;
}

// Не-калибровочные записи (SET/RESET/FORMAT/SAVE): preparedEffective уже
// рассчитан вызывающим по §2.2 п.3. 1 — применено и сохранено, 0 — прежнее
// состояние доказано (ничего не применять), <0 — неопределённо (1А: прежнее
// подтверждённое отображается, записи заблокированы до §2.5).
static int persistNonCal(const Config &savedNew, const Config &effectiveNew, uint8_t kindCode,
                         uint8_t spanMask = 3) {
  if (flashUnknown) return -1;
  if (!flashAvailableChecked()) return 0;
  if (!configRangesValid(savedNew)) return 0;
  const Journal<ConfigFlash>::SaveOutcome outcome = journalSaveClassified(savedNew);
  if (outcome == Journal<ConfigFlash>::SaveVerified) {
    flashUnknown = false;
    pendingApply = PendingApply();
    applyConfig(effectiveNew);
    calTx.noteSaved(savedNew, true);
    return 1;
  }
  if (outcome == Journal<ConfigFlash>::SaveVerifiedOld) return 0;
  flashUnknown = true;
  pendingApply.active = true;
  pendingApply.kind = static_cast<PendingKind>(kindCode);
  pendingApply.spanMask = spanMask;
  pendingApply.preparedSaved = savedNew;
  pendingApply.preparedEffective = effectiveNew;
  return -1;
}

static bool effectivePairNeedsCheck(const PedalConfig &pedal) { return pedal.zeroKnown; }

// §2.2 п.3: effective для не-калибровочной записи поверх сохранённого снимка.
// DZ/кривая/точки применяются всегда; ноль/span — с сохранением рабочей базы
// (автоноль RAM) выбранного канала. Последнее слово — maxKnown из savedNew.
static Config computeEffectiveForSaved(const Config &savedNew, const Config &currentEff,
                                       uint8_t spanMask = 3) {
  Config eff = currentEff;
  for (unsigned i = 0; i < 2; ++i) {
    eff.pedals[i].deadzone = savedNew.pedals[i].deadzone;
    eff.pedals[i].curve = savedNew.pedals[i].curve;
    eff.pedals[i].maxKnown = savedNew.pedals[i].maxKnown;
    for (unsigned j = 0; j < PointCount; ++j)
      eff.pedals[i].points[j] = savedNew.pedals[i].points[j];
    // R1/R6/M3: span пересчитывается только для каналов, чей span фактически
    // затронут операцией (маска из результата разбора). Незатронутая педаль
    // сохраняет свою временную effective-пару полностью.
    if (!((spanMask >> i) & 1u)) continue;
    if (savedNew.pedals[i].zeroKnown) {
      if (currentEff.pedals[i].zeroKnown) {
        const int64_t top = static_cast<int64_t>(savedNew.pedals[i].zero) + savedNew.pedals[i].span;
        const int64_t span = top - currentEff.pedals[i].zero;
        eff.pedals[i].zero = currentEff.pedals[i].zero;
        eff.pedals[i].span = static_cast<int32_t>(span);
        eff.pedals[i].zeroKnown = true;
      }
      // нет рабочей базы: ноль/span/zeroKnown остаются текущими (сбор продолжается)
    } else {
      if (currentEff.pedals[i].zeroKnown) {
        eff.pedals[i].zero = currentEff.pedals[i].zero;
        eff.pedals[i].span = savedNew.pedals[i].span;
        eff.pedals[i].zeroKnown = true;
      }
      // нет рабочей базы: span применится при принятии автонуля через
      // autoZeroSavedSpan (обновляется после подтверждённой записи в .ino)
    }
  }
  return eff;
}

static bool effectiveRangesValid(const Config &eff, uint8_t spanMask = 3) {
  // M3: проверяется только effective-пара фактически затронутого span канала;
  // неизменённая пара другой педали не пересчитывается и не отклоняет команду.
  for (unsigned i = 0; i < 2; ++i) {
    if (!((spanMask >> i) & 1u)) continue;
    if (effectivePairNeedsCheck(eff.pedals[i]) &&
        !rangeValid(eff.pedals[i].zero, eff.pedals[i].span)) return false;
  }
  return true;
}

// После подтверждённой записи без рабочей базы обновить span ожидания автонуля.
static void noteConfirmedSpanForPendingAutoZero(const Config &savedNew) {
  for (unsigned i = 0; i < 2; ++i) {
    Hx711Pedal &pedal = *channels[i];
    if (pedal.autoZeroPending && !pedal.zeroKnown) {
      pedal.autoZeroSavedSpan = savedNew.pedals[i].span;
      pedal.autoZeroSavedZero = savedNew.pedals[i].zero;
      pedal.autoZeroHasSaved = savedNew.pedals[i].zeroKnown;
    }
  }
}

// §2.5: обычный LOAD (flash=0) и доказанное прежнее состояние после
// неопределённой записи. Только чтение; автоноль заново не запускается.
static void applyLoadedForLoad(const Config &loaded, bool wasLoaded) {
  if (!wasLoaded) {
    // R2/M3: известная база потеряна — каналы с прежним known без временной
    // пары инвалидируются (ось 0 до перезапуска/FORMAT), сбор не запускается.
    Config eff = currentConfig();
    for (unsigned i = 0; i < 2; ++i) {
      if (calTx.savedOk && calTx.saved.pedals[i].zeroKnown &&
          eff.pedals[i].zeroKnown && !channels[i]->autoZeroPending) {
        eff.pedals[i].zeroKnown = false;
        applyPedalConfig(i, eff.pedals[i]);
      }
    }
    calTx.noteNoSaved(defaults());
    return;
  }
  Config eff = currentConfig();
  for (unsigned i = 0; i < 2; ++i) {
    const PedalConfig &lp = loaded.pedals[i];
    const PedalConfig &cp = eff.pedals[i];
    // R2/M3: DZ/curve/точки/maxKnown загруженной записи применяются всегда.
    eff.pedals[i].deadzone = lp.deadzone;
    eff.pedals[i].curve = lp.curve;
    eff.pedals[i].maxKnown = lp.maxKnown;
    for (unsigned j = 0; j < PointCount; ++j)
      eff.pedals[i].points[j] = lp.points[j];
    if (lp.zeroKnown && calTx.savedOk && lp.zero == calTx.saved.pedals[i].zero &&
        cp.zeroKnown) {
      const int64_t top = static_cast<int64_t>(lp.zero) + lp.span;
      const int64_t span = top - cp.zero;
      if (span >= MinSpan && span <= MaxSpan && rangeValid(cp.zero, static_cast<int32_t>(span))) {
        eff.pedals[i].zero = cp.zero;
        eff.pedals[i].span = static_cast<int32_t>(span);
        eff.pedals[i].zeroKnown = true;
      } else {
        eff.pedals[i].zero = lp.zero;
        eff.pedals[i].span = lp.span;
        eff.pedals[i].zeroKnown = true;
      }
    } else if (!lp.zeroKnown) {
      // временная пара / продолжающийся сбор канала не трогаем
    } else {
      eff.pedals[i].zero = lp.zero;
      eff.pedals[i].span = lp.span;
      eff.pedals[i].zeroKnown = true;
    }
  }
  applyConfig(eff);
  calTx.noteSaved(loaded, true);
}

// §2.5: LOAD доказал новую запись спорной операции — применить подготовленное.
static void applyPendingResolutionNew(uint32_t now) {
  if (pendingApply.kind == PendingFormat) {
    const Config def = defaults();
    applyConfig(def);
    calTx.noteSaved(def, true);
    pendingApply = PendingApply();
    startAutoZeroOnce(def, now);
    return;
  }
  if (pendingApply.kind == PendingCalSave) {
    Config eff = currentConfig();
    const int ch = calTx.channel;
    eff.pedals[ch] = pendingApply.preparedSaved.pedals[ch];
    if (calTx.kind == PedalCal::KindMax && calTx.autoZeroApplied) {
      eff.pedals[ch].zero = PedalCal::clampAbs(calTx.autoZeroZero);
      eff.pedals[ch].span = calTx.candidateTop - eff.pedals[ch].zero;
    }
    applyPedalConfig(ch, eff.pedals[ch]);
    calTx.noteSaved(pendingApply.preparedSaved, true);
    pendingApply = PendingApply();
    return;
  }
  // R2/M3: применяются только поля затронутой операции поверх ТЕКУЩЕЙ
  // effective — живой автоноль, завершившийся после попытки, не затирается.
  {
    Config eff = currentConfig();
    for (unsigned i = 0; i < 2; ++i) {
      const PedalConfig &sp = pendingApply.preparedSaved.pedals[i];
      eff.pedals[i].deadzone = sp.deadzone;
      eff.pedals[i].curve = sp.curve;
      eff.pedals[i].maxKnown = sp.maxKnown;
      for (unsigned j = 0; j < PointCount; ++j)
        eff.pedals[i].points[j] = sp.points[j];
      // M3: span применяется только к фактически затронутым каналам операции;
      // актуальная RAM-компенсация другой педали сохраняется.
      if ((pendingApply.spanMask >> i) & 1u) {
        if (sp.zeroKnown && eff.pedals[i].zeroKnown) {
          const int64_t top = static_cast<int64_t>(sp.zero) + sp.span;
          const int64_t span = top - eff.pedals[i].zero;
          if (span >= MinSpan && span <= MaxSpan &&
              rangeValid(eff.pedals[i].zero, static_cast<int32_t>(span))) {
            eff.pedals[i].span = static_cast<int32_t>(span);
          } else {
            eff.pedals[i].zero = sp.zero;
            eff.pedals[i].span = sp.span;
            eff.pedals[i].zeroKnown = true;
          }
        } else if (!sp.zeroKnown && eff.pedals[i].zeroKnown) {
          // M3 (final audit): span применяется только если рабочая пара с новым
          // span остаётся допустимой при актуальном RAM-нуле канала; иначе
          // сохраняется валидная рабочая пара (saved-пара при этом доказана).
          if (rangeValid(eff.pedals[i].zero, sp.span))
            eff.pedals[i].span = sp.span;
        }
        // нет рабочей базы: ноль/span остаются текущими (сбор продолжается)
      }
    }
    applyConfig(eff);
  }
  calTx.noteSaved(pendingApply.preparedSaved, true);
  noteConfirmedSpanForPendingAutoZero(pendingApply.preparedSaved);
  pendingApply = PendingApply();
}

static void startAutoZeroOnce(const Config &config, uint32_t now) {
  brake.calChannel = 0;
  throttle.calChannel = 1;
  const bool savedB = calTx.savedOk && config.pedals[0].zeroKnown;
  const bool savedT = calTx.savedOk && config.pedals[1].zeroKnown;
  const Config &saved = calTx.saved;
  brake.startAutoZero(saved.pedals[0].zero, saved.pedals[0].span, savedB, now);
  throttle.startAutoZero(saved.pedals[1].zero, saved.pedals[1].span, savedT, now);
}

static const char *loadReasonName(LoadReason reason) {
  switch (reason) {
    case LoadLoaded: return "Loaded";
    case LoadCorrupted: return "Corrupted";
    case LoadIncompatible: return "Incompatible";
    default: return "Empty";
  }
}

static bool loadConfig() {
  const uint32_t now = millis();
  if (!ConfigFlash::available()) {
    const Config config = defaults();
    applyConfig(config);
    calTx.noteNoSaved(config);
    flashUnknown = true;  // §2.1: недоступный журнал блокирует записи
    startAutoZeroOnce(config, now);
    queueCfg("Empty");
    return false;
  }
  Config config;
  bool ambiguous = false;
  const LoadReason reason = journalLoadVerifiedChecked(config, ambiguous);
  if (ambiguous) {
    // §2.5 (reboot): два сканирования разошлись — подтверждённой записи в
    // этом запуске нет, записи заблокированы до достоверного LOAD.
    const Config def = defaults();
    applyConfig(def);
    calTx.noteNoSaved(def);
    flashUnknown = true;
    startAutoZeroOnce(def, now);
    queueCfg("Corrupted");
    return true;
  }
  applyConfig(config);
  // E9.2 (H4): saved-снимок = только реально загруженная committed-запись.
  // При Empty/Corrupted/Incompatible сохранённой конфигурации нет (cs=0).
  if (reason == LoadLoaded) calTx.noteSaved(config, true);
  else calTx.noteNoSaved(config);
  flashUnknown = false;
  startAutoZeroOnce(config, now);
  queueCfg(loadReasonName(reason));
  return true;
}

// R3: пригодность выбранного канала в точке исполнения команды.
static bool selectedSignalOk(int ch, uint32_t now) {
  if (ch < 0 || ch > 1) return false;
  Hx711Pedal &pedal = *channels[ch];
  return pedal.valid && pedal.signalFresh(now) && !pedal.protocolError;
}

// E9.1: единый откат при отказе датчика/потере связи/heartbeat.
// R1: откатывается только выбранный канал транзакции.
static void calAbort() {
  Config config = currentConfig();
  const int ch = calTx.channel;
  calTx.cancel(config, true);
  applyPedalConfig(ch, config.pedals[ch]);
}

// ============================================================
//  Команды по Serial
// ============================================================
bool streaming = false;
uint32_t lastStreamMs = 0;

// E3: единый арбитр CDC-строк. Ответы на команды, STREAM и DIAG-кадры
// передаются только целими строками; приоритет ответов действует на
// границах строк. Логика целиком находится в pedal_diag.h и покрыта тестами.
static PedalDiag::Tx tx;

struct CdcSink {
  bool ready() const { return usbTxReady(usbSerialPart.endpoints[0].address); }
  unsigned packetSize() const { return usbSerialPart.endpoints[0].pmaSize; }
  unsigned write(const uint8_t *data, unsigned length) const {
    return composite_cdcacm_tx(data, length);
  }
};
static CdcSink cdcSink;

static void queueReply(const char *line) { tx.queueReply(line); }

static bool txBusy() { return tx.replyPending(); }

static void pointsCsv(const Hx711Pedal &pedal, char *text) {
  for (unsigned i = 0; i < PointCount; ++i)
    text += sprintf(text, i ? ",%u" : "%u", (unsigned)pedal.points[i]);
}

// E14.2 (§2.1/§2.4): q=0 — обычный GET без q/a; q!=0 — адресный снимок.
static void sendStatus(uint32_t q = 0, uint32_t a = 0) {
  syncConfigRev();
  char b[PointCount * 6], t[PointCount * 6];
  pointsCsv(brake, b);
  pointsCsv(throttle, t);
  const uint32_t now = millis();
  const bool savedOk = calTx.savedOk;
  const Config def = defaults();
  uint8_t knownMask = 0;
  uint8_t maxKnownMask = 0;
  if (savedOk) {
    for (unsigned i = 0; i < 2; ++i) {
      if (calTx.saved.pedals[i].zeroKnown) knownMask |= static_cast<uint8_t>(1u << i);
      if (calTx.saved.pedals[i].maxKnown) maxKnownMask |= static_cast<uint8_t>(1u << i);
    }
  }
  const int size = formatStatus(tx.replyBuffer(), tx.replyCapacity(),
      FIRMWARE_VERSION, PROTOCOL_VERSION,
      brake.zero, brake.span, brake.deadzone, brake.curve,
      brake.filtered, brake.axis(now), brake.rejected,
      throttle.zero, throttle.span, throttle.deadzone, throttle.curve,
      throttle.filtered, throttle.axis(now), throttle.rejected,
      brake.alive(now), throttle.alive(now),
      b, t,
      calTx.status(),
      savedOk ? calTx.savedZero(0) : 0,
      savedOk ? calTx.savedSpan(0) : def.pedals[0].span,
      savedOk ? calTx.savedZero(1) : 0,
      savedOk ? calTx.savedSpan(1) : def.pedals[1].span,
      (unsigned)AxisMax,
      savedOk ? 1 : 0, knownMask, maxKnownMask,
      savedOk ? journalGenerationValue() : 0,
      flashUnknown ? 1 : 0, configRev,
      q, a);
  if (size < 0) {
    if (q != 0) {
      const int len = snprintf(tx.replyBuffer(), tx.replyCapacity(),
                               "ERR status op=GET ch=? a=%lu q=%lu\n",
                               (unsigned long)a, (unsigned long)q);
      if (len > 0) tx.submitReply(len);
    } else {
      queueReply("ERR status");
    }
  } else {
    tx.submitReply(size);
  }
}

static bool parseAddressedGet(const char *cmd, uint32_t &q) {
  const char prefix[] = "GET q=";
  const unsigned plen = sizeof(prefix) - 1;
  if (strncmp(cmd, prefix, plen) != 0) return false;
  const char *p = cmd + plen;
  if (*p < '0' || *p > '9') return false;
  uint64_t v = 0;
  while (*p >= '0' && *p <= '9') {
    v = v * 10 + (uint64_t)(*p - '0');
    if (v > 0xFFFFFFFFull) return false;
    ++p;
  }
  if (*p != '\0' || v == 0) return false;
  q = static_cast<uint32_t>(v);
  return true;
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

static const char *setFields(char *fields, Config &config, uint8_t &spanMask) {
  char *next;
  for (char *token = strtok_r(fields, " \t", &next); token;
       token = strtok_r(nullptr, " \t", &next)) {
    char *equals = strchr(token, '=');
    if (!equals || equals <= token + 1) return "ERR syntax";
    const int index = pedalIndex(equals[-1]);
    if (index < 0) return "ERR pedal";
    equals[-1] = '\0';
    // M3: имя поля регистронезависимо; суффикс канала уже разобран pedalIndex
    // (spanb/spanB/SpanB — один канал). Маска строится из результата разбора,
    // а не поиском подстрок по сырой команде.
    for (char *p = token; *p; ++p)
      if (*p >= 'A' && *p <= 'Z') *p = static_cast<char>(*p - 'A' + 'a');
    char *end;
    errno = 0;
    const long value = strtol(equals + 1, &end, 10);
    if (end == equals + 1 || *end || errno == ERANGE) return "ERR value";
    PedalConfig &pedal = config.pedals[index];
    if (strcmp(token, "dz") == 0) pedal.deadzone = constrain(value, 0, MaxDeadzone);
    else if (strcmp(token, "curve") == 0) pedal.curve = constrain(value, 0, UserCurve);
    else if (strcmp(token, "span") == 0) {
      if (value < MinSpan) return "ERR range";
      if (value > MaxSpan) return "ERR range";
      // E9.3 (FW-03): отклоняем технически недопустимый диапазон до изменения
      // RAM/Flash. Проверка сохранённых координат (persist), не effective.
      if (!rangeValid(pedal.zero, static_cast<int32_t>(value))) return "ERR range";
      pedal.span = value;
      spanMask = static_cast<uint8_t>(spanMask | (1u << index));
    } else return "ERR field";
  }
  return nullptr;
}

static bool commandIsKnownWrite(const char *cmd) {
  return strncmp(cmd, "SETCUSTOM ", 10) == 0 || strncmp(cmd, "SETCURVE ", 9) == 0 ||
         strncmp(cmd, "SET ", 4) == 0 || strcmp(cmd, "FORMAT") == 0 ||
         strcmp(cmd, "RESET") == 0 || strcmp(cmd, "SAVE") == 0;
}

// E14.2 (§2.5): LOAD — только чтение. При flash=1 сначала повторное
// разрешение спорной операции (или boot-сканирование без RAM-снимка).
static void handleLoadCommand(uint32_t now) {
  if (flashUnknown) {
    bool isNew = false;
    uint16_t proven = 0;
    Config provenConfig;
    if (journalHasPendingUnknown() && journalResolvePending(isNew, proven, provenConfig)) {
      flashUnknown = false;
      if (isNew) {
        applyPendingResolutionNew(now);
      } else {
        // R2/M3: применяется именно доказанное классификатором состояние, без
        // третьего одиночного чтения журнала. Доказанное отсутствие записи —
        // wasLoaded=false: saved остаётся 0/gen=0 с заводскими saved-полями.
        applyLoadedForLoad(provenConfig, !resolveNoRecord);
      }
      queueReply("OK");
      return;
    }
    if (!journalHasPendingUnknown() && flashAvailableChecked()) {
      Config loaded;
      bool ambiguous = false;
      const LoadReason reason = journalLoadVerifiedChecked(loaded, ambiguous);
      if (!ambiguous) {
        flashUnknown = false;
        applyLoadedForLoad(loaded, reason == LoadLoaded);
        queueReply("OK");
        return;
      }
    }
    queueReply("ERR flash unknown");
    return;
  }
  if (!flashAvailableChecked()) { queueReply("ERR flash"); return; }
  Config loaded;
  bool ambiguous = false;
  const LoadReason reason = journalLoadVerifiedChecked(loaded, ambiguous);
  if (ambiguous) {
    // R2: неоднозначное чтение обычного LOAD блокирует записи как flash=1.
    flashUnknown = true;
    queueReply("ERR flash unknown");
    return;
  }
  applyLoadedForLoad(loaded, reason == LoadLoaded);
  queueReply("OK");
}

static void handleCommand(char *cmd, uint32_t now) {
  while (*cmd == ' ' || *cmd == '\t') ++cmd;
  size_t length = strlen(cmd);
  while (length && (cmd[length - 1] == ' ' || cmd[length - 1] == '\t')) cmd[--length] = '\0';
  if (!length) return;
  calTx.flashBlocked = flashUnknown;

  // E14.2 (§2.3): heartbeat обновляют только PING и синтаксически принятые
  // команды текущего подключения; мусор и отказы адресации — нет.
  if (strcmp(cmd, "PING") == 0) { calTx.noteCommand(now); queueReply("PONG"); return; }
  if (strcmp(cmd, "GET") == 0) { calTx.noteCommand(now); sendStatus(); return; }
  uint32_t getQ = 0;
  if (parseAddressedGet(cmd, getQ)) {
    if (!calTx.acceptQuery(getQ)) {
      const int len = snprintf(tx.replyBuffer(), tx.replyCapacity(),
                               "ERR cal stale op=GET ch=? a=%lu q=%lu\n",
                               (unsigned long)calTx.attempt(), (unsigned long)getQ);
      if (len > 0) tx.submitReply(len);
      return;
    }
    calTx.noteCommand(now);
    sendStatus(getQ, calTx.attempt());
    return;
  }

  // STREAM и DIAG разрешены во всех состояниях транзакции (арбитр Tx E3).
  bool diagEnabled = false;
  if (parseDiagCommand(cmd, diagEnabled)) {
    calTx.noteCommand(now);
    diagLog.setEnabled(diagEnabled);
    if (diagEnabled) gCfgPending = true;
    queueReply("OK");
    return;
  }
  if (strcmp(cmd, "STREAM ON") == 0 || strcmp(cmd, "STREAM OFF") == 0) {
    calTx.noteCommand(now);
    streaming = cmd[8] == 'N';
    queueReply("OK");
    return;
  }

  // Команды калибровки разбираются единым ядром (§2.4). config — выход ядра:
  // Preview-effective при COMMIT OK, baseline при Cancel/Retry/ошибках Save.
  // Применяем его для всех адресных ответов кроме синтаксического мусора
  // (там config не менялся) — это и есть откат при ERR flash (CAL-02).
  Config config = currentConfig();
  const char *calReply = calTx.handleSave(cmd, config, now);
  if (!calReply) calReply = calTx.handle(cmd, config, now, CompositeSerial.isConnected());
  if (calReply) {
    const bool addressed = strncmp(calReply, "OK", 2) == 0 ||
                           strstr(calReply, "op=") != nullptr;
    if (addressed) applyPedalConfig(calTx.channel, config.pedals[calTx.channel]);
    queueReply(calReply);
    return;
  }

  // Все остальные команды конфигурации заблокированы во время транзакции.
  if (calTx.active()) { queueReply("ERR cal busy"); return; }
  if (strcmp(cmd, "LOAD") == 0) { handleLoadCommand(now); return; }

  const bool knownWrite = commandIsKnownWrite(cmd);
  if (flashUnknown && knownWrite) { queueReply("ERR flash unknown"); return; }
  if (!knownWrite) { queueReply("ERR unknown cmd"); return; }

  // Не-калибровочные записи выполняются над СОХРАНЁННЫМ снимком (calTx.saved),
  // а не над эффективной конфигурацией с RAM-автонолем. Если сохранённой
  // конфигурации нет (cs=0) — база defaults() с zeroKnown=false.
  const Config baseBefore = persistBase(calTx.saved, calTx.savedOk);
  Config persist = baseBefore;
  const Config currentEff = currentConfig();
  const char *error = nullptr;
  PendingKind pendingKind = PendingNonCal;
  uint8_t spanMask = 0;
  if (strncmp(cmd, "SETCUSTOM ", 10) == 0) {
    const int index = pedalIndex(cmd[10]);
    if (index < 0 || cmd[11] != ' ') error = "ERR pedal";
    else error = setPoints(cmd + 12, persist.pedals[index]);
  } else if (strncmp(cmd, "SETCURVE ", 9) == 0) {
    const int index = pedalIndex(cmd[9]);
    if (index < 0 || cmd[10] != ' ') error = "ERR pedal";
    else error = parseSetCurve(cmd + 11, persist.pedals[index]);
  } else if (strncmp(cmd, "SET ", 4) == 0) {
    error = setFields(cmd + 4, persist, spanMask);
  } else if (strcmp(cmd, "FORMAT") == 0) {
    persist = defaults();
    pendingKind = PendingFormat;
  } else if (strcmp(cmd, "RESET") == 0) {
    spanMask = 3;
    const Config initial = defaults();
    for (unsigned i = 0; i < 2; ++i) {
      persist.pedals[i].span = initial.pedals[i].span;
      persist.pedals[i].deadzone = initial.pedals[i].deadzone;
      persist.pedals[i].curve = initial.pedals[i].curve;
      persist.pedals[i].maxKnown = false;  // MX-3А
    }
  }
  // SAVE: persist остаётся прежним сохранённым снимком (идемпотентная запись).

  if (!error && strncmp(cmd, "SET ", 4) == 0) {
    // MX-2В: сброс бита только педали с фактически изменившимся saved-span.
    for (unsigned i = 0; i < 2; ++i) {
      if (persist.pedals[i].span != baseBefore.pedals[i].span)
        persist.pedals[i].maxKnown = false;
    }
  }
  Config effective = (pendingKind == PendingFormat)
                         ? persist
                         : computeEffectiveForSaved(persist, currentEff, spanMask);
  if (!error && !configRangesValid(persist)) error = "ERR range";
  if (!error && pendingKind != PendingFormat && !effectiveRangesValid(effective, spanMask))
    error = "ERR range";

  if (error) { queueReply(error); return; }
  calTx.noteCommand(now);
  const int rc = persistNonCal(persist, effective, pendingKind, spanMask);
  if (rc < 0) { queueReply("ERR flash unknown"); return; }
  if (rc == 0) { queueReply("ERR flash"); return; }
  noteConfirmedSpanForPendingAutoZero(persist);
  if (pendingKind == PendingFormat) startAutoZeroOnce(defaults(), now);
  queueReply("OK");
}

// Колбэки для парсера команд из pedal_protocol.h.
static void onCommandComplete(const char* cmd, uint32_t now) {
  handleCommand(const_cast<char*>(cmd), now);
}
static void onCommandErrorLine() {
  queueReply("ERR line");  // INT-03: отклонённая команда
}

// Обработка одного байта входящей команды (INT-03).
// Делегирует общую логику из pedal_protocol.h. E14.2 FW-03: состояние вынесено
// в статическую переменную файла, чтобы сбрасываться при разрыве CDC.
static CommandParserState cmdParserState;
static void processCommandByte(char c, uint32_t now) {
  processCommandByte(cmdParserState, c, now, onCommandComplete, onCommandErrorLine);
}

// R7/L2: остаток RX после disconnect выбрасывается порциями ≤64 байт за
// итерацию главного цикла и не обрабатывается даже при быстром reconnect,
// пока RX не опустеет полностью; сброс парсера/q/Tx — на первой
// disconnected-итерации и повторно в момент окончания выброса.
static bool discardStaleRx = false;

static void serviceCommands() {
  if (!CompositeSerial.isConnected()) {
    streaming = false;
    diagLog.setEnabled(false);
    tx.reset();
    cmdParserState = CommandParserState();  // FW-03: хвост битой строки не становится префиксом следующей команды
    calTx.resetAddressing();                // §2.4: граница q — на CDC-сеанс
    discardStaleRx = true;
    for (uint8_t i = 0; i < 64 && CompositeSerial.available(); ++i) CompositeSerial.read();
    if (!CompositeSerial.available()) discardStaleRx = false;
    return;
  }

  if (discardStaleRx) {
    for (uint8_t i = 0; i < 64 && CompositeSerial.available(); ++i) CompositeSerial.read();
    if (CompositeSerial.available()) return;  // ещё не опустела: команды не исполняются
    discardStaleRx = false;
    cmdParserState = CommandParserState();
    calTx.resetAddressing();
    tx.reset();
  }

  tx.flush(cdcSink);
  // E9.2 (H5): пассивный вывод причины загрузки — при подключении
  // Diagnostics после старта и повторно при включении диагностики.
  if (gCfgPending && !txBusy()) {
    gCfgPending = false;
    tx.queueReply(gCfgLine);
  }
  for (uint8_t i = 0; i < 64 && !txBusy() && CompositeSerial.available(); ++i) {
    const char c = (char)CompositeSerial.read();
    processCommandByte(c, millis());
  }
  // CDC и команды (включая запись Flash) могли занять время.
  const uint32_t now = millis();
  if (streaming && !txBusy() && (now - lastStreamMs >= 100)) {
    lastStreamMs = now;
    const int length = snprintf(tx.replyBuffer(), tx.replyCapacity(),
        "STREAM rawB=%ld axB=%u rawT=%ld axT=%u validB=%u validT=%u zB=%ld zT=%ld\n",
        (long)brake.filtered, (unsigned)brake.axis(now),
        (long)throttle.filtered, (unsigned)throttle.axis(now),
        (unsigned)brake.alive(now), (unsigned)throttle.alive(now),
        (long)brake.zero, (long)throttle.zero);
    tx.submitReply(length);
  }
  // E9.1: потоковые сообщения калибровки идут через тот же арбитр Tx.
  // E14.2: CAL_ABORT прерывания попытки — перед candidate/progress.
  if (!txBusy() && calTx.abortPending) {
    const int length = strlen(calTx.abortLine);
    calTx.abortPending = false;
    if (length < (int)tx.replyCapacity()) {
      memcpy(tx.replyBuffer(), calTx.abortLine, length + 1);
      tx.submitReply(length);
    }
  } else if (!txBusy() && calTx.candidatePending) {
    const int length = strlen(calTx.candidateLine);
    calTx.candidatePending = false;
    if (length < (int)tx.replyCapacity()) {
      memcpy(tx.replyBuffer(), calTx.candidateLine, length + 1);
      tx.submitReply(length);
    }
  } else if (!txBusy() && calTx.progressPending) {
    const int length = strlen(calTx.progressLine);
    calTx.progressPending = false;
    if (length < (int)tx.replyCapacity()) {
      memcpy(tx.replyBuffer(), calTx.progressLine, length + 1);
      tx.submitReply(length);
    }
  }
  tx.flush(cdcSink);
}

void setup() {
  enableDebugPorts();

  pinMode(PIN_LED, OUTPUT);
  digitalWrite(PIN_LED, HIGH);

  brake.begin(PIN_BRAKE_DT, PIN_BRAKE_SCK);
  throttle.begin(PIN_THR_DT, PIN_THR_SCK);
  brake.calChannel = 0;
  throttle.calChannel = 1;
  calTx.writer = persistForCal;
  calTx.abort = calAbort;
  calTx.signalOk = &selectedSignalOk;
  brake.revProvider = &syncRevNow;
  throttle.revProvider = &syncRevNow;
  tx.attach(diagLog);

  loadConfig();

  USBComposite.setProductId(0x5710);
  USBComposite.setManufacturerString("STM32");
  USBComposite.setProductString("Racing Pedals");
  USBComposite.clear();
  HID.begin(CompositeSerial, kPedalHidDescriptor, sizeof(kPedalHidDescriptor));
  joystick.begin();
  joystick.setManualReportMode(true);
}

void loop() {
  const uint32_t tickMs = millis();
  // E9.1: таймауты/heartbeat обрабатываются ДО опроса HX711 и CDC,
  // в том числе при отсутствии подключения.
  calTx.tick(tickMs, CompositeSerial.isConnected());
  // E14.2 (§2.1): rev фиксируется на момент чтения HX711; после опроса —
  // повторная синхронизация для DATA/HID этой же итерации.
  syncConfigRev();  // кадры получат rev через revProvider в момент вычисления
  // E3: опрос датчиков выполняется до диагностики и HID.
  // Диагностика пассивно читает состояние и не влияет на HID.
  brake.poll(PedalDiag::ChannelBrake);
  throttle.poll(PedalDiag::ChannelThrottle);
  syncConfigRev();
  // E14.2 (§2.3): выбранный канал без свежего отсчёта >=150 мс прерывает
  // транзакцию до обслуживания Save; соседний канал транзакцию не откатывает.
  if (calTx.active()) {
    Hx711Pedal &selected = *channels[calTx.channel];
    if (!selected.signalFresh(millis())) {
      calTx.queueAbort("sensor");
      calAbort();
    }
  }
  // Метка HID должна быть не старше lastMs обоих принятых отсчётов.
  const uint32_t hidMs = millis();
  reportAxes(brake.axis(hidMs), throttle.axis(hidMs), hidMs);
  serviceCommands();

  // Индикация должна учитывать время, прошедшее при обслуживании CDC.
  const uint32_t now = millis();
  const bool bOk = brake.alive(now);
  const bool tOk = throttle.alive(now);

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

