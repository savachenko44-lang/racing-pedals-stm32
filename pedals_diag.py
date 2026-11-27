"""Диагностика точности педалей: читает STREAM с платы и считает шум/шаг/задержку.

Запуск:
  python pedals_diag.py COM3 6

Во время замера педаль держать неподвижно (или нажимать медленно — тогда
смотрим гистограмму значений). Вывод: сводка по raw и axis для тормоза и газа.
"""

import os
import sys
import time
import statistics
from collections import Counter

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from pedals_config import WinSerial  # noqa: E402


def read_reply(ser, wait=0.6):
    end = time.time() + wait
    lines = []
    while time.time() < end:
        n = ser.in_waiting
        if n:
            lines.append(ser.read(n).decode("ascii", errors="ignore"))
        else:
            time.sleep(0.02)
    return "".join(lines)


def parse_tokens(payload):
    out = {}
    for tok in payload.split():
        if "=" in tok:
            k, v = tok.split("=", 1)
            try:
                out[k] = int(v)
            except ValueError:
                pass
    return out


def summarize(name, values):
    if not values:
        print(f"  {name}: нет данных")
        return
    lo, hi = min(values), max(values)
    print(
        f"  {name}: n={len(values)} min={lo} max={hi} "
        f"размах={hi - lo} среднее={statistics.mean(values):.1f} "
        f"sigma={statistics.pstdev(values):.2f}"
    )
    cnt = Counter(values)
    print("    гистограмма (значение: кол-во): " + ", ".join(
        f"{k}:{v}" for k, v in cnt.most_common(12)))


def main():
    port = sys.argv[1] if len(sys.argv) > 1 else "COM3"
    seconds = float(sys.argv[2]) if len(sys.argv) > 2 else 6.0

    ser = WinSerial(port, 115200, timeout=0.2)
    try:
        read_reply(ser, 0.3)
        ser.write("PING\n")
        print("PING ->", read_reply(ser, 0.5).strip())

        ser.write("GET\n")
        cfg = read_reply(ser, 0.6)
        print("GET  ->", cfg.strip())

        ser.write("STREAM ON\n")
        read_reply(ser, 0.4)

        raw_b, raw_t, ax_b, ax_t = [], [], [], []
        stamps = []
        buf = ""
        end = time.time() + seconds
        while time.time() < end:
            n = ser.in_waiting
            if not n:
                time.sleep(0.01)
                continue
            buf += ser.read(n).decode("ascii", errors="ignore")
            while "\n" in buf:
                line, buf = buf.split("\n", 1)
                if line.startswith("STREAM "):
                    d = parse_tokens(line[7:])
                    stamps.append(time.time())
                    raw_b.append(d.get("rawB", 0))
                    raw_t.append(d.get("rawT", 0))
                    ax_b.append(d.get("axB", 0))
                    ax_t.append(d.get("axT", 0))

        ser.write("STREAM OFF\n")
        read_reply(ser, 0.3)

        print(f"\nОтсчётов: {len(stamps)} за {seconds:.1f} с")
        if len(stamps) > 1:
            diffs = [b - a for a, b in zip(stamps, stamps[1:])]
            print(f"Период STREAM: средний {statistics.mean(diffs)*1000:.1f} мс, "
                  f"макс {max(diffs)*1000:.1f} мс")

        t0 = stamps[0] if stamps else time.time()
        print("\nВРЕМЕННОЙ РЯД (t, rawB, axB)")
        for t, rb, ab in zip(stamps, raw_b, ax_b):
            print(f"  {t - t0:6.2f}  {rb:8d}  {ab:4d}")

        print("\nТОРМОЗ")
        summarize("rawB", raw_b)
        summarize("axB ", ax_b)
        print("\nГАЗ")
        summarize("rawT", raw_t)
        summarize("axT ", ax_t)
    finally:
        ser.close()


if __name__ == "__main__":
    main()
