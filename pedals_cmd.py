"""Отправить команды на педали по COM и показать ответ.

Запуск: python pedals_cmd.py COM3 "SET dzB=1 dzT=1" "CAL0 B" "GET"
"""

import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from pedals_config import WinSerial  # noqa: E402


def main():
    if len(sys.argv) < 3:
        print("Использование: python pedals_cmd.py COM3 <команда> [команда...]")
        return
    port = sys.argv[1]
    ser = WinSerial(port, 115200, timeout=0.2)
    try:
        time.sleep(0.2)
        ser.read(4096)
        for cmd in sys.argv[2:]:
            print(f">>> {cmd}")
            ser.write(cmd + "\n")
            end = time.time() + 0.7
            answer = ""
            while time.time() < end:
                n = ser.in_waiting
                if n:
                    answer += ser.read(n).decode("ascii", errors="ignore")
                    if "\n" in answer:
                        break
                else:
                    time.sleep(0.02)
            print("<<< " + answer.strip())
    finally:
        ser.close()


if __name__ == "__main__":
    main()
