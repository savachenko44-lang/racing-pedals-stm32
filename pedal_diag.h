#pragma once

// ============================================================
//  E3: диагностическая телеметрия прошивки Racing Pedals 2.0
//
//  Модуль только НАБЛЮДАЕТ за измерением HX711. Он не меняет
//  фильтрацию, калибровку, кривые, мёртвые зоны и HID.
//  Записи создаются в момент реального чтения HX711 (около 80 SPS
//  на канал), а не по таймеру STREAM.
// ============================================================

#include <stddef.h>
#include <stdint.h>
#include <stdio.h>

namespace PedalDiag {

constexpr uint8_t ChannelBrake = 0;
constexpr uint8_t ChannelThrottle = 1;

// Глубина кольцевого буфера записей. При переполнении запись
// отбрасывается и увеличивается счётчик потерь канала.
constexpr unsigned RecordCapacity = 8;

// Вид записи: измерение HX711 или потеря валидности без нового отсчёта.
enum RecordKind : uint8_t {
  KindSample = 0,
  KindValidityLoss = 1
};

struct Sample {
  uint32_t ts;        // millis() момента чтения HX711 (unsigned wraparound)
  uint32_t seq;       // номер измерения канала, 1-based; у статуса — последний номер
  int32_t raw;        // исходный код HX711 до любой фильтрации
  int32_t median;     // медиана, реально использованная алгоритмом
  int32_t filtered;   // результат этапа фильтрации (E8.2: Median3, совпадает с median)
  uint16_t hid;       // рассчитанное значение оси (не факт отправки HID)
  uint8_t valid;      // 1 — датчик валиден в момент измерения
  uint8_t channel;    // ChannelBrake / ChannelThrottle
  uint8_t kind;       // KindSample / KindValidityLoss
  uint8_t accepted;   // 1 — отсчёт вошёл в обработку, 0 — отбракован
  uint8_t medianUsed; // 1 — этап медианы выполнялся для этого отсчёта
  uint8_t filteredUsed;// 1 — этап фильтрации выполнялся для этого отсчёта
  // E9.6: диагностические счётчики (только DIAGSTAT).
  uint32_t noReady;
  uint32_t perr;
  uint32_t rej;
  uint32_t v2i;
  uint32_t maxgap;
  uint32_t rev;         // E14.2: ревизия эффективной конфигурации в момент измерения
};

// След обработки конкретного отсчёта, заполняется в applySample().
// Значения полей отражают то, что алгоритм действительно использовал.
struct ProcessingTrace {
  int32_t median;
  int32_t filtered;
  bool accepted;
  bool medianUsed;
  bool filteredUsed;

  ProcessingTrace()
      : median(0), filtered(0), accepted(false),
        medianUsed(false), filteredUsed(false) {}
};

class Log {
 public:
  Log() { reset(); }

  // Включение обнуляет счётчики и буфер. По умолчанию диагностика выключена.
  void setEnabled(bool on) {
    enabled = on;
    reset();
  }

  void reset() {
    head = 0;
    tail = 0;
    count = 0;
    seq[0] = 0;
    seq[1] = 0;
    lost[0] = 0;
    lost[1] = 0;
  }

  // Вызывается один раз на каждое успешно прочитанное измерение канала.
  // Номер измерения увеличивается даже при потере записи, чтобы получатель
  // мог обнаружить пропуск по разности seq.
  bool push(uint8_t channel, const Sample& sample) {
    if (!enabled || channel > ChannelThrottle) return false;
    ++seq[channel];
    return store(channel, sample, seq[channel], KindSample);
  }

  // Потеря валидности без нового отсчёта: не создаёт фиктивное измерение.
  // seq остаётся номером последнего реального измерения.
  bool pushValidityLoss(uint8_t channel, const Sample& sample) {
    if (!enabled || channel > ChannelThrottle) return false;
    return store(channel, sample, seq[channel], KindValidityLoss);
  }

  bool pending() const { return count != 0; }

  bool pop(uint8_t& channel, Sample& sample) {
    if (count == 0) return false;
    channel = records[head].channel;
    sample = records[head];
    head = (head + 1) % RecordCapacity;
    --count;
    return true;
  }

  bool enabled;
  Sample records[RecordCapacity];
  uint8_t head;
  uint8_t tail;
  uint8_t count;
  uint32_t seq[2];
  uint32_t lost[2];

 private:
  bool store(uint8_t channel, const Sample& sample, uint32_t number, uint8_t kind) {
    if (count >= RecordCapacity) {
      ++lost[channel];
      return false;
    }
    Sample copy = sample;
    copy.seq = number;
    copy.channel = channel;
    copy.kind = kind;
    records[tail] = copy;
    tail = (tail + 1) % RecordCapacity;
    ++count;
    return true;
  }
};

// Формат кадра зафиксирован для Diagnostics 1.0.0 (E4).
// Возвращает длину строки без '\0' или -1 при нехватке буфера.
static int formatDiag(char* buf, size_t size, uint8_t channel,
                      const Sample& sample, uint32_t dropped) {
  const char name = channel == ChannelThrottle ? 'T' : 'B';
  int length;
  if (sample.kind == KindValidityLoss) {
    length = snprintf(buf, size,
        "DIAGSTAT ch=%c seq=%lu t=%lu valid=0 drop=%lu"
        " noReady=%lu perr=%lu rej=%lu v2i=%lu maxgap=%lu rev=%lu\n",
        name, (unsigned long)sample.seq, (unsigned long)sample.ts,
        (unsigned long)dropped,
        (unsigned long)sample.noReady, (unsigned long)sample.perr,
        (unsigned long)sample.rej, (unsigned long)sample.v2i,
        (unsigned long)sample.maxgap, (unsigned long)sample.rev);
  } else {
    length = snprintf(buf, size,
        "DIAG ch=%c seq=%lu t=%lu raw=%ld med=%ld fil=%ld hid=%u valid=%u"
        " acc=%u mused=%u fused=%u drop=%lu rev=%lu\n",
        name,
        (unsigned long)sample.seq, (unsigned long)sample.ts,
        (long)sample.raw, (long)sample.median, (long)sample.filtered,
        (unsigned)sample.hid, (unsigned)sample.valid,
        (unsigned)sample.accepted, (unsigned)sample.medianUsed,
        (unsigned)sample.filteredUsed, (unsigned long)dropped,
        (unsigned long)sample.rev);
  }
  if (length < 0 || (size_t)length >= size) return -1;
  return length;
}

// ============================================================
//  Общая для прошивки и тестов логика передачи CDC.
//
//  Ключевое правило: строка передаётся атомарно. Как только начата
//  передача DIAG-строки, она завершается до отправки ответа на команду
//  или STREAM. Приоритет ответов действует только на границах строк.
//  Ожидание готовности endpoint отсутствует: за вызов flush() передаётся
//  не более одного пакета, при занятом endpoint передача откладывается.
// ============================================================
class Tx {
 public:
  enum Owner { Idle = 0, Reply = 1, Diagnostic = 2 };

  Tx() {
    owner = Idle;
    replyLength = replySent = diagLength = diagSent = 0;
    log = nullptr;
  }

  void attach(Log& source) { log = &source; }

  // Буфер ответа на команду / DATA / STREAM.
  char* replyBuffer() { return reply; }
  size_t replyCapacity() const { return sizeof(reply); }

  void submitReply(int length) {
    if (length < 0 || (size_t)length >= sizeof(reply)) {
      replyLength = replySent = 0;
      return;
    }
    replyLength = static_cast<unsigned>(length);
    replySent = 0;
  }

  void queueReply(const char* line) {
    if (replyPending()) return;
    const int length = snprintf(reply, sizeof(reply), "%s\n", line);
    submitReply(length);
  }

  bool replyPending() const { return replySent < replyLength; }
  bool diagPending() const { return diagSent < diagLength; }
  bool busy() const { return replyPending() || diagPending(); }
  Owner active() const { return owner; }

  // DIAG OFF не обрывает начатую строку: очищается только очередь записей.
  void clearQueue() {
    if (log) log->reset();
  }

  // Потеря связи: обнуляются оба буфера и состояние арбитра.
  void reset() {
    owner = Idle;
    replyLength = replySent = diagLength = diagSent = 0;
    if (log) log->reset();
  }

  // Sink: ready(), packetSize(), write(data, length).
  template<class Sink>
  void flush(Sink& sink) {
    if (owner == Reply) { sendReply(sink); return; }
    if (owner == Diagnostic) { sendDiag(sink); return; }

    // Граница строк: сначала ответы на команды и STREAM.
    if (replyPending()) { owner = Reply; sendReply(sink); return; }
    if (log && log->enabled && log->pending()) {
      uint8_t channel = 0;
      Sample sample;
      if (log->pop(channel, sample)) {
        const int length = formatDiag(diag, sizeof(diag), channel,
                                      sample, log->lost[channel]);
        if (length < 0) { ++log->lost[channel]; return; }
        diagLength = static_cast<unsigned>(length);
        diagSent = 0;
        owner = Diagnostic;
        sendDiag(sink);
      }
    }
  }

 private:
  template<class Sink>
  void sendReply(Sink& sink) {
    if (!replyPending()) { owner = Idle; return; }
    if (!sink.ready()) return;
    unsigned chunk = sink.packetSize();
    const unsigned remaining = replyLength - replySent;
    if (chunk > remaining) chunk = remaining;
    replySent += sink.write(reinterpret_cast<const uint8_t*>(reply + replySent), chunk);
    if (replySent >= replyLength) { replyLength = replySent = 0; owner = Idle; }
  }

  template<class Sink>
  void sendDiag(Sink& sink) {
    if (!diagPending()) { owner = Idle; return; }
    if (!sink.ready()) return;
    unsigned chunk = sink.packetSize();
    const unsigned remaining = diagLength - diagSent;
    if (chunk > remaining) chunk = remaining;
    diagSent += sink.write(reinterpret_cast<const uint8_t*>(diag + diagSent), chunk);
    if (diagSent >= diagLength) { diagLength = diagSent = 0; owner = Idle; }
  }

  char reply[512];  // E14.2 (§2.1): полный DATA с новыми полями
  char diag[224];
  unsigned replyLength;
  unsigned replySent;
  unsigned diagLength;
  unsigned diagSent;
  Owner owner;
  Log* log;
};

}  // namespace PedalDiag

// Глобальный журнал создаётся прошивкой (.ino) и тестовым стендом.
extern PedalDiag::Log diagLog;
