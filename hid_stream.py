"""Чтение осей джойстика через winmm (не занимает COM-порт).

Запуск: python hid_stream.py 10
Показывает X (тормоз) и Y (газ) в «сырых» значениях Windows.
"""

import ctypes
import sys
import time
from ctypes import wintypes
from collections import Counter

winmm = ctypes.WinDLL("winmm")


class JOYCAPSW(ctypes.Structure):
    _fields_ = [
        ("wMid", wintypes.WORD), ("wPid", wintypes.WORD),
        ("szPname", wintypes.WCHAR * 32),
        ("wXmin", wintypes.UINT), ("wXmax", wintypes.UINT),
        ("wYmin", wintypes.UINT), ("wYmax", wintypes.UINT),
        ("wZmin", wintypes.UINT), ("wZmax", wintypes.UINT),
        ("wNumButtons", wintypes.UINT),
        ("wPeriodMin", wintypes.UINT), ("wPeriodMax", wintypes.UINT),
        ("wRmin", wintypes.UINT), ("wRmax", wintypes.UINT),
        ("wUmin", wintypes.UINT), ("wUmax", wintypes.UINT),
        ("wVmin", wintypes.UINT), ("wVmax", wintypes.UINT),
        ("wCaps", wintypes.UINT), ("wMaxAxes", wintypes.UINT),
        ("wNumAxes", wintypes.UINT), ("wMaxButtons", wintypes.UINT),
        ("szRegKey", wintypes.WCHAR * 32),
        ("szOEMVxD", wintypes.WCHAR * 260),
    ]


def joy_name(idx):
    caps = JOYCAPSW()
    if winmm.joyGetDevCapsW(idx, ctypes.byref(caps), ctypes.sizeof(caps)) == 0:
        if (caps.wMid, caps.wPid) == (0x1EAF, 0x5710):
            return "Racing Pedals"
        return caps.szPname
    return "?"


class JOYINFOEX(ctypes.Structure):
    _fields_ = [
        ("dwSize", wintypes.DWORD), ("dwFlags", wintypes.DWORD),
        ("dwXpos", wintypes.DWORD), ("dwYpos", wintypes.DWORD),
        ("dwZpos", wintypes.DWORD), ("dwRpos", wintypes.DWORD),
        ("dwUpos", wintypes.DWORD), ("dwVpos", wintypes.DWORD),
        ("dwButtons", wintypes.DWORD), ("dwButtonNumber", wintypes.DWORD),
        ("dwPOV", wintypes.DWORD), ("dwReserved1", wintypes.DWORD),
        ("dwReserved2", wintypes.DWORD),
    ]


def find_joysticks():
    found = []
    for idx in range(16):
        info = JOYINFOEX()
        info.dwSize = ctypes.sizeof(info)
        info.dwFlags = 0xFF
        if winmm.joyGetPosEx(idx, ctypes.byref(info)) == 0:
            found.append((idx, joy_name(idx), info.dwXpos, info.dwYpos))
    return found


def main():
    seconds = float(sys.argv[1]) if len(sys.argv) > 1 else 10.0
    devices = find_joysticks()
    if not devices:
        print("Джойстик не найден")
        return
    print("Найдены джойстики:")
    for d in devices:
        print("  ID=%d  %s  X=%d Y=%d" % d)
    idx = devices[0][0]
    for d in devices:
        if d[1] == "Racing Pedals":
            idx = d[0]
            break
    if len(sys.argv) > 2:
        idx = int(sys.argv[2])
    print(f"Читаем ID={idx} ({joy_name(idx)})")

    xs, ys, stamps = [], [], []
    end = time.time() + seconds
    while time.time() < end:
        info = JOYINFOEX()
        info.dwSize = ctypes.sizeof(info)
        info.dwFlags = 0xFF
        if winmm.joyGetPosEx(idx, ctypes.byref(info)) == 0:
            stamps.append(time.time())
            xs.append(info.dwXpos)
            ys.append(info.dwYpos)
        time.sleep(0.05)

    print(f"Отсчётов: {len(xs)}")
    t0 = stamps[0] if stamps else time.time()
    print("\nВРЕМЯ  X(тормоз)  Y(газ)")
    for t, x, y in zip(stamps, xs, ys):
        print(f"  {t - t0:5.2f}  {x:6d}  {y:6d}")

    for name, vals in (("X/тормоз", xs), ("Y/газ", ys)):
        if vals:
            print(f"\n{name}: min={min(vals)} max={max(vals)} "
                  f"размах={max(vals) - min(vals)} уников={len(set(vals))}")
            print("  топ значений: " + ", ".join(
                f"{k}:{v}" for k, v in Counter(vals).most_common(10)))


if __name__ == "__main__":
    main()
