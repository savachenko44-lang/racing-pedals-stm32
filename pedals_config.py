"""Приложение настройки педалей STM32F103 + HX711.

Без внешних зависимостей: работает с COM-портом через Windows API (ctypes).
Запуск: python pedals_config.py  (Python 3, есть в Windows)
"""

import ctypes
from ctypes import wintypes
import queue
import threading
import time
import winreg

import tkinter as tk
from tkinter import ttk, messagebox, scrolledtext


CURVES = ["Линейная", "Прогрессивная (x^2)", "Регрессивная (sqrt)", "S-кривая (smoothstep)"]

# ---------------- Windows serial (без pyserial) ----------------
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
OPEN_EXISTING = 3
INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value


class COMSTAT(ctypes.Structure):
    _fields_ = [("flags", wintypes.DWORD),
                ("cbInQue", wintypes.DWORD),
                ("cbOutQue", wintypes.DWORD)]


class DCB(ctypes.Structure):
    _fields_ = [("DCBlength", wintypes.DWORD),
                ("BaudRate", wintypes.DWORD),
                ("fBinary", wintypes.DWORD),
                ("fParity", wintypes.DWORD),
                ("fOutxCtsFlow", wintypes.DWORD),
                ("fOutxDsrFlow", wintypes.DWORD),
                ("fDtrControl", wintypes.DWORD),
                ("fDsrSensitivity", wintypes.DWORD),
                ("fTXContinueOnXoff", wintypes.DWORD),
                ("fOutX", wintypes.DWORD),
                ("fInX", wintypes.DWORD),
                ("fErrorChar", wintypes.DWORD),
                ("fNull", wintypes.DWORD),
                ("fRtsControl", wintypes.DWORD),
                ("fAbortOnError", wintypes.DWORD),
                ("fDummy2", wintypes.DWORD),
                ("wReserved", wintypes.WORD),
                ("XonLim", wintypes.WORD),
                ("XoffLim", wintypes.WORD),
                ("ByteSize", wintypes.BYTE),
                ("Parity", wintypes.BYTE),
                ("StopBits", wintypes.BYTE),
                ("XonChar", ctypes.c_char),
                ("XoffChar", ctypes.c_char),
                ("ErrorChar", ctypes.c_char),
                ("EofChar", ctypes.c_char),
                ("EvtChar", ctypes.c_char),
                ("wReserved1", wintypes.WORD)]


class COMMTIMEOUTS(ctypes.Structure):
    _fields_ = [("ReadIntervalTimeout", wintypes.DWORD),
                ("ReadTotalTimeoutMultiplier", wintypes.DWORD),
                ("ReadTotalTimeoutConstant", wintypes.DWORD),
                ("WriteTotalTimeoutMultiplier", wintypes.DWORD),
                ("WriteTotalTimeoutConstant", wintypes.DWORD)]


class WinSerial:
    def __init__(self, port, baud=115200, timeout=0.1):
        self.handle = kernel32.CreateFileA(
            ("\\\\.\\" + port).encode("ascii"),
            GENERIC_READ | GENERIC_WRITE,
            0, None, OPEN_EXISTING, 0, None)
        if self.handle == INVALID_HANDLE_VALUE or self.handle == 0:
            raise OSError(ctypes.get_last_error(), f"Не удалось открыть {port}")

        # DCB
        dcb = DCB()
        dcb.DCBlength = ctypes.sizeof(dcb)
        if not kernel32.GetCommState(self.handle, ctypes.byref(dcb)):
            self.close()
            raise OSError(ctypes.get_last_error(), "GetCommState")
        # BuildCommDCB задаёт 8N1
        if not kernel32.BuildCommDCBA(b"115200,n,8,1", ctypes.byref(dcb)):
            self.close()
            raise OSError(ctypes.get_last_error(), "BuildCommDCB")
        dcb.BaudRate = baud
        if not kernel32.SetCommState(self.handle, ctypes.byref(dcb)):
            self.close()
            raise OSError(ctypes.get_last_error(), "SetCommState")

        to = COMMTIMEOUTS()
        to.ReadIntervalTimeout = 50
        to.ReadTotalTimeoutMultiplier = 0
        to.ReadTotalTimeoutConstant = int(timeout * 1000)
        to.WriteTotalTimeoutMultiplier = 0
        to.WriteTotalTimeoutConstant = int(timeout * 1000)
        kernel32.SetCommTimeouts(self.handle, ctypes.byref(to))

        self.port = port
        self._closed = False

    @property
    def in_waiting(self):
        err = wintypes.DWORD()
        cs = COMSTAT()
        if kernel32.ClearCommError(self.handle, ctypes.byref(err), ctypes.byref(cs)):
            return cs.cbInQue
        return 0

    def read(self, n):
        buf = ctypes.create_string_buffer(n)
        read = wintypes.DWORD(0)
        if kernel32.ReadFile(self.handle, buf, n, ctypes.byref(read), None):
            return buf.raw[:read.value]
        return b""

    def write(self, data):
        if isinstance(data, str):
            data = data.encode("ascii")
        written = wintypes.DWORD(0)
        if kernel32.WriteFile(self.handle, data, len(data), ctypes.byref(written), None):
            return written.value
        return 0

    def close(self):
        if not self._closed and self.handle:
            kernel32.CloseHandle(self.handle)
            self._closed = True
            self.handle = 0


def list_ports():
    ports = []
    try:
        key = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DEVICEMAP\SERIALCOMM")
        i = 0
        while True:
            try:
                _, val, _ = winreg.EnumValue(key, i)
                ports.append(val)
                i += 1
            except OSError:
                break
        winreg.CloseKey(key)
    except OSError:
        pass

    # fallback: сканирование COM1..COM32
    if not ports:
        for i in range(1, 33):
            try:
                s = WinSerial(f"COM{i}", timeout=0.05)
                s.close()
                ports.append(f"COM{i}")
            except OSError:
                pass

    def keyfun(p):
        digits = "".join(ch for ch in p if ch.isdigit())
        return int(digits) if digits else 0

    return sorted(set(ports), key=keyfun)


# ---------------- GUI ----------------
class PedalApp:
    def __init__(self, root):
        self.root = root
        self.root.title("Настройка педалей STM32 (HX711)")
        self.root.geometry("720x620")

        self.ser = None
        self.rx_queue = queue.Queue()
        self.stop_event = threading.Event()
        self.reader_thread = None

        self._build_ui()
        self._poll_queue()

    def _build_ui(self):
        top = ttk.Frame(self.root, padding=8)
        top.pack(fill=tk.X)

        ttk.Label(top, text="COM-порт:").pack(side=tk.LEFT)
        self.port_var = tk.StringVar()
        self.port_combo = ttk.Combobox(top, textvariable=self.port_var, width=18, state="readonly")
        self.port_combo.pack(side=tk.LEFT, padx=4)
        self._refresh_ports()
        ttk.Button(top, text="Обновить", command=self._refresh_ports).pack(side=tk.LEFT)
        self.connect_btn = ttk.Button(top, text="Подключить", command=self._toggle_connect)
        self.connect_btn.pack(side=tk.LEFT, padx=4)
        self.status_lbl = ttk.Label(top, text="Отключено", foreground="red")
        self.status_lbl.pack(side=tk.LEFT, padx=8)

        vals = ttk.LabelFrame(self.root, text="Текущие значения", padding=8)
        vals.pack(fill=tk.X, padx=8, pady=4)
        self.raw_b = tk.StringVar(value="rawB: -")
        self.ax_b = tk.StringVar(value="axisB: -")
        self.raw_t = tk.StringVar(value="rawT: -")
        self.ax_t = tk.StringVar(value="axisT: -")
        ttk.Label(vals, textvariable=self.raw_b).grid(row=0, column=0, sticky="w", padx=8)
        ttk.Label(vals, textvariable=self.ax_b).grid(row=0, column=1, sticky="w", padx=8)
        ttk.Label(vals, textvariable=self.raw_t).grid(row=1, column=0, sticky="w", padx=8)
        ttk.Label(vals, textvariable=self.ax_t).grid(row=1, column=1, sticky="w", padx=8)

        cal = ttk.LabelFrame(self.root, text="Калибровка", padding=8)
        cal.pack(fill=tk.X, padx=8, pady=4)
        ttk.Button(cal, text="Ноль: Тормоз", command=lambda: self._send("CAL0 B")).grid(row=0, column=0, padx=4, pady=2)
        ttk.Button(cal, text="Ноль: Газ", command=lambda: self._send("CAL0 T")).grid(row=0, column=1, padx=4, pady=2)
        ttk.Button(cal, text="Упор: Тормоз", command=lambda: self._send("CALMAX B")).grid(row=0, column=2, padx=4, pady=2)
        ttk.Button(cal, text="Упор: Газ", command=lambda: self._send("CALMAX T")).grid(row=0, column=3, padx=4, pady=2)
        ttk.Label(cal, text="Порядок: 'Ноль' в покое, затем 'Упор' в полном ходе").grid(row=1, column=0, columnspan=4, sticky="w")

        cfg = ttk.LabelFrame(self.root, text="Настройки отклика", padding=8)
        cfg.pack(fill=tk.X, padx=8, pady=4)

        ttk.Label(cfg, text="Мёртвая зона Тормоз (%):").grid(row=0, column=0, sticky="w")
        self.dz_b = tk.IntVar(value=0)
        ttk.Scale(cfg, from_=0, to=30, orient=tk.HORIZONTAL, variable=self.dz_b, length=200).grid(row=0, column=1, padx=4)
        self.dz_b_lbl = ttk.Label(cfg, text="0")
        self.dz_b_lbl.grid(row=0, column=2)
        self.dz_b.trace_add("write", lambda *_: self.dz_b_lbl.config(text=str(self.dz_b.get())))

        ttk.Label(cfg, text="Мёртвая зона Газ (%):").grid(row=1, column=0, sticky="w")
        self.dz_t = tk.IntVar(value=0)
        ttk.Scale(cfg, from_=0, to=30, orient=tk.HORIZONTAL, variable=self.dz_t, length=200).grid(row=1, column=1, padx=4)
        self.dz_t_lbl = ttk.Label(cfg, text="0")
        self.dz_t_lbl.grid(row=1, column=2)
        self.dz_t.trace_add("write", lambda *_: self.dz_t_lbl.config(text=str(self.dz_t.get())))

        ttk.Label(cfg, text="Кривая Тормоз:").grid(row=2, column=0, sticky="w")
        self.curve_b = tk.StringVar(value=CURVES[0])
        ttk.Combobox(cfg, textvariable=self.curve_b, values=CURVES, state="readonly", width=26).grid(row=2, column=1, padx=4)

        ttk.Label(cfg, text="Кривая Газ:").grid(row=3, column=0, sticky="w")
        self.curve_t = tk.StringVar(value=CURVES[0])
        ttk.Combobox(cfg, textvariable=self.curve_t, values=CURVES, state="readonly", width=26).grid(row=3, column=1, padx=4)

        btns = ttk.Frame(cfg)
        btns.grid(row=4, column=0, columnspan=3, pady=6)
        ttk.Button(btns, text="Применить", command=self._apply).pack(side=tk.LEFT, padx=4)
        ttk.Button(btns, text="Сохранить (flash)", command=lambda: self._send("SAVE")).pack(side=tk.LEFT, padx=4)
        ttk.Button(btns, text="Сбросить по умолчанию", command=self._reset).pack(side=tk.LEFT, padx=4)
        ttk.Button(btns, text="Прочитать из устройства", command=self._get).pack(side=tk.LEFT, padx=4)

        logf = ttk.LabelFrame(self.root, text="Лог", padding=4)
        logf.pack(fill=tk.BOTH, expand=True, padx=8, pady=4)
        self.log = scrolledtext.ScrolledText(logf, height=12, state=tk.DISABLED)
        self.log.pack(fill=tk.BOTH, expand=True)

    def _refresh_ports(self):
        ports = list_ports()
        self.port_combo["values"] = ports
        if ports and not self.port_var.get():
            self.port_var.set(ports[0])

    def _toggle_connect(self):
        if self.ser is None:
            self._connect()
        else:
            self._disconnect()

    def _connect(self):
        port = self.port_var.get()
        if not port:
            messagebox.showerror("Ошибка", "Выберите COM-порт")
            return
        try:
            self.ser = WinSerial(port, 115200, timeout=0.1)
        except Exception as e:
            messagebox.showerror("Ошибка", str(e))
            self.ser = None
            return
        self.stop_event.clear()
        self.reader_thread = threading.Thread(target=self._reader, daemon=True)
        self.reader_thread.start()
        self.connect_btn.config(text="Отключить")
        self.status_lbl.config(text=f"Подключено: {port}", foreground="green")
        time.sleep(0.5)
        self._send("PING")
        self._send("STREAM ON")
        self._get()

    def _disconnect(self):
        self.stop_event.set()
        if self.reader_thread:
            self.reader_thread.join(timeout=1)
        if self.ser:
            try:
                self.ser.close()
            except Exception:
                pass
        self.ser = None
        self.connect_btn.config(text="Подключить")
        self.status_lbl.config(text="Отключено", foreground="red")

    def _send(self, cmd):
        if not self.ser:
            self._log(f">>> {cmd} (не подключено)")
            return
        try:
            self.ser.write(cmd + "\n")
            self._log(f">>> {cmd}")
        except Exception as e:
            self._log(f"Ошибка отправки: {e}")

    def _reader(self):
        buf = ""
        while not self.stop_event.is_set():
            try:
                n = self.ser.in_waiting
                if n:
                    data = self.ser.read(n).decode("ascii", errors="ignore")
                    buf += data
                    while "\n" in buf:
                        line, buf = buf.split("\n", 1)
                        line = line.strip()
                        if line:
                            self.rx_queue.put(line)
                else:
                    time.sleep(0.02)
            except Exception as e:
                self.rx_queue.put(f"ERR {e}")
                break

    def _poll_queue(self):
        try:
            while True:
                line = self.rx_queue.get_nowait()
                self._handle_line(line)
        except queue.Empty:
            pass
        self.root.after(50, self._poll_queue)

    def _handle_line(self, line):
        self._log(f"<<< {line}")
        if line.startswith("DATA ") or line.startswith("STREAM "):
            self._parse_data(line.split(" ", 1)[1])

    def _parse_data(self, payload):
        for tok in payload.split():
            if "=" not in tok:
                continue
            k, v = tok.split("=", 1)
            try:
                val = int(v)
            except ValueError:
                continue
            if k == "rawB":
                self.raw_b.set(f"rawB: {val}")
            elif k == "axB":
                self.ax_b.set(f"axisB: {val}")
            elif k == "rawT":
                self.raw_t.set(f"rawT: {val}")
            elif k == "axT":
                self.ax_t.set(f"axisT: {val}")
            elif k == "dB":
                self.dz_b.set(val)
            elif k == "dT":
                self.dz_t.set(val)
            elif k == "cB":
                if 0 <= val < len(CURVES):
                    self.curve_b.set(CURVES[val])
            elif k == "cT":
                if 0 <= val < len(CURVES):
                    self.curve_t.set(CURVES[val])

    def _apply(self):
        dz_b = self.dz_b.get()
        dz_t = self.dz_t.get()
        cb = CURVES.index(self.curve_b.get())
        ct = CURVES.index(self.curve_t.get())
        self._send(f"SET dzB={dz_b} dzT={dz_t} curveB={cb} curveT={ct}")

    def _reset(self):
        if messagebox.askyesno("Сброс", "Сбросить настройки к значениям по умолчанию?"):
            self._send("RESET")
            self._get()

    def _get(self):
        self._send("GET")

    def _log(self, text):
        self.log.config(state=tk.NORMAL)
        self.log.insert(tk.END, text + "\n")
        self.log.see(tk.END)
        self.log.config(state=tk.DISABLED)


def main():
    root = tk.Tk()
    PedalApp(root)
    root.mainloop()


if __name__ == "__main__":
    main()
