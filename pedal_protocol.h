#pragma once

#include "pedal_storage.h"

#include <cstdio>
#include <cstring>

using namespace PedalStorage;

// ============================================================
//  Производственная логика протокола (общая для прошивки и тестов)
// ============================================================

// Версия протокола (отдельная от версии прошивки).
// Протокол 2.0 вводит команду SETCURVE и поле proto в DATA.
constexpr char PROTOCOL_VERSION[] = "2.0.0";

// E3: отдельные команды включения/выключения диагностики.
// По умолчанию диагностика выключена и не передаёт кадры DIAG.
constexpr char DIAG_ON[] = "DIAG ON";
constexpr char DIAG_OFF[] = "DIAG OFF";

static bool parseDiagCommand(const char* cmd, bool& enabled) {
  if (strcmp(cmd, DIAG_ON) == 0) { enabled = true; return true; }
  if (strcmp(cmd, DIAG_OFF) == 0) { enabled = false; return true; }
  return false;
}

// Форматирование строки DATA.
// Возвращает длину сформированной строки (без завершающего \0) или
// отрицательное значение, если буфер слишком мал.
static int formatStatus(char* buf, size_t size,
    const char* fwVersion, const char* protoVersion,
    int32_t zB, int32_t sB, uint16_t dB, uint16_t cB,
    int32_t rawB, uint16_t axB, uint32_t rejB,
    int32_t zT, int32_t sT, uint16_t dT, uint16_t cT,
    int32_t rawT, uint16_t axT, uint32_t rejT,
    uint8_t validB, uint8_t validT,
    const char* customB, const char* customT)
{
    int size_ = snprintf(buf, size,
        "DATA ver=%s proto=%s zB=%ld sB=%ld dB=%u cB=%u rawB=%ld axB=%u rejB=%lu"
        " zT=%ld sT=%ld dT=%u cT=%u rawT=%ld axT=%u rejT=%lu"
        " validB=%u validT=%u customB=%s customT=%s\n",
        fwVersion, protoVersion,
        (long)zB, (long)sB, (unsigned)dB, (unsigned)cB,
        (long)rawB, (unsigned)axB, (unsigned long)rejB,
        (long)zT, (long)sT, (unsigned)dT, (unsigned)cT,
        (long)rawT, (unsigned)axT, (unsigned long)rejT,
        (unsigned)validB, (unsigned)validT,
        customB, customT);
    if (size_ < 0 || size_ >= (int)size) return -1;
    return size_;
}

// E9.1: capability-поле cs и снимок сохранённых sz*/ss*. Присутствие cs
// служит признаком поддержки cal API; версия протокола остаётся 2.0.0.
// E14.2 (§2.1/§2.4/§2.6): calapi/saved/known/maxknown/gen/flash/rev и пара
// q/a адресного снимка (q=0 — обычный GET: полей q/a в строке нет).
static int formatStatus(char* buf, size_t size,
    const char* fwVersion, const char* protoVersion,
    int32_t zB, int32_t sB, uint16_t dB, uint16_t cB,
    int32_t rawB, uint16_t axB, uint32_t rejB,
    int32_t zT, int32_t sT, uint16_t dT, uint16_t cT,
    int32_t rawT, uint16_t axT, uint32_t rejT,
    uint8_t validB, uint8_t validT,
    const char* customB, const char* customT,
    uint8_t cs, int32_t szB, int32_t ssB, int32_t szT, int32_t ssT,
    unsigned axMax,
    uint8_t saved, uint8_t knownMask, uint8_t maxKnownMask,
    uint16_t generation, uint8_t flash, uint32_t rev,
    uint32_t q, uint32_t a)
{
    char qpart[48];
    qpart[0] = '\0';
    if (q != 0) {
        snprintf(qpart, sizeof(qpart), " q=%lu a=%lu",
                 (unsigned long)q, (unsigned long)a);
    }
    int size_ = snprintf(buf, size,
        "DATA ver=%s proto=%s zB=%ld sB=%ld dB=%u cB=%u rawB=%ld axB=%u rejB=%lu"
        " zT=%ld sT=%ld dT=%u cT=%u rawT=%ld axT=%u rejT=%lu"
        " validB=%u validT=%u customB=%s customT=%s"
        " cs=%u calapi=1 saved=%u known=%u maxknown=%u gen=%u flash=%u rev=%lu%s"
        " szB=%ld ssB=%ld szT=%ld ssT=%ld axmax=%u\n",
        fwVersion, protoVersion,
        (long)zB, (long)sB, (unsigned)dB, (unsigned)cB,
        (long)rawB, (unsigned)axB, (unsigned long)rejB,
        (long)zT, (long)sT, (unsigned)dT, (unsigned)cT,
        (long)rawT, (unsigned)axT, (unsigned long)rejT,
        (unsigned)validB, (unsigned)validT,
        customB, customT,
        (unsigned)cs, (unsigned)saved, (unsigned)knownMask, (unsigned)maxKnownMask,
        (unsigned)generation, (unsigned)flash, (unsigned long)rev, qpart,
        (long)szB, (long)ssB, (long)szT, (long)ssT,
        axMax);
    if (size_ < 0 || size_ >= (int)size) return -1;
    return size_;
}

// Парсинг команды SETCURVE (производственная логика).
// Формат: SETCURVE <B|T> <9 точек через запятую> <режим>
// Возвращает nullptr при успехе, или строку с ошибкой.
static const char* parseSetCurve(const char* input, PedalConfig& pedal)
{
    // input указывает на первые цифры точек (после "SETCURVE B ")
    const char* p = input;

    // Парсим 9 точек
    uint16_t points[PointCount];
    for (unsigned i = 0; i < PointCount; ++i) {
        if (!*p) return "ERR count";
        char* end;
        errno = 0;
        const long value = strtol(p, &end, 10);
        if (end == p || errno == ERANGE || value < 0 || value > AxisMax) return "ERR value";
        if (*end != (i == PointCount - 1 ? ' ' : ',')) return "ERR count";
        points[i] = static_cast<uint16_t>(value);
        p = end + 1;
    }

    // Пропускаем пробел перед режимом
    while (*p == ' ') ++p;

    // Парсим режим кривой
    char* end;
    errno = 0;
    const long curve = strtol(p, &end, 10);
    if (end == p || errno == ERANGE || curve < 0 || curve > UserCurve) return "ERR value";
    if (*end != '\0') return "ERR count";

    // Все параметры валидны — применяем согласованно
    for (unsigned i = 0; i < PointCount; ++i)
        pedal.points[i] = points[i];
    pedal.curve = static_cast<uint16_t>(curve);
    return nullptr;
}

// Состояние парсера команд (общее для прошивки и тестов).
struct CommandParserState {
    char buf[192];
    uint8_t length = 0;
    bool overflow = false;
    bool hasNul = false;
};

// Обработка одного байта входящей команды (INT-03).
// onCommand — вызывается при получении полной команды (перед \n).
// onErrorLine — вызывается при отклонении команды (переполнение или NUL).
static void processCommandByte(CommandParserState& state, char c, uint32_t now,
    void (*onCommand)(const char*, uint32_t),
    void (*onErrorLine)())
{
    if (c == '\n') {
        if (state.overflow || state.hasNul) {
            if (onErrorLine) onErrorLine();
        } else if (state.length) {
            state.buf[state.length] = '\0';
            if (onCommand) onCommand(state.buf, now);
        }
        state.length = 0;
        state.overflow = false;
        state.hasNul = false;
    } else if (c != '\r' && !state.overflow) {
        if (c == '\0') {
            state.hasNul = true;
        } else if (state.length < sizeof(state.buf) - 1) {
            state.buf[state.length++] = c;
        } else {
            state.overflow = true;
        }
    }
}
