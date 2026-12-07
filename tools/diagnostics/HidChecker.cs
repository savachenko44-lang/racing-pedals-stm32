using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using RacingPedals.Diagnostics.Core;

namespace RacingPedals.Diagnostics.Core
{
    public interface IHidSource
    {
        bool IsRunning { get; }
        void Start();
        void Stop();
        event Action<HostHidSample> SampleReceived;
        event Action<string> StatusChanged;
    }

    // Независимое получение фактических значений осей Windows через winmm.
    // Это НЕ расчётное поле hid из DIAG-кадра. Хост-временные метки хранятся
    // отдельно; физическую задержку без внешнего эталона не измеряем.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct JoyCapsW
    {
        public ushort wMid;
        public ushort wPid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint wXmin, wXmax, wYmin, wYmax, wZmin, wZmax;
        public uint wNumButtons;
        public uint wPeriodMin, wPeriodMax;
        public uint wRmin, wRmax, wUmin, wUmax, wVmin, wVmax;
        public uint wCaps, wMaxAxes, wNumAxes, wMaxButtons;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szRegKey;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szOEMVxD;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JoyInfoEx
    {
        public uint dwSize;
        public uint dwFlags;
        public uint dwXpos, dwYpos, dwZpos, dwRpos, dwUpos, dwVpos;
        public uint dwButtons, dwButtonNumber, dwPOV, dwReserved1, dwReserved2;
    }

    public sealed class WinmmHidSource : IHidSource
    {
        const uint JoyReturnAll = 0xFF;
        const ushort VendorId = 0x1EAF;
        const ushort ProductId = 0x5710;

        [DllImport("winmm.dll", EntryPoint = "joyGetNumDevs")]
        static extern uint JoyGetNumDevs();

        [DllImport("winmm.dll", EntryPoint = "joyGetDevCapsW", CharSet = CharSet.Unicode)]
        static extern uint JoyGetDevCapsW(uint device, ref JoyCapsW caps, uint size);

        [DllImport("winmm.dll", EntryPoint = "joyGetPosEx")]
        static extern uint JoyGetPosEx(uint device, ref JoyInfoEx info);

        Thread thread;
        volatile bool running;
        uint deviceIndex;
        string deviceName;
        JoyCapsW selectedCaps;
        bool hasCaps;

        public event Action<HostHidSample> SampleReceived;
        public event Action<string> StatusChanged;

        public bool IsRunning { get { return running; } }
        public string DeviceName { get { return deviceName; } }
        public bool HasCaps { get { return hasCaps; } }
        public JoyCapsW SelectedCaps { get { return selectedCaps; } }

        public void Start()
        {
            if (running) return;
            uint count = JoyGetNumDevs();
            bool found = false;
            for (uint i = 0; i < count; i++)
            {
                JoyCapsW caps = new JoyCapsW();
                uint capsResult = JoyGetDevCapsW(i, ref caps, (uint)Marshal.SizeOf(typeof(JoyCapsW)));
                if (capsResult != 0) continue;
                bool vidPidMatch = caps.wMid == VendorId && caps.wPid == ProductId;
                bool nameMatch = caps.szPname != null &&
                    caps.szPname.IndexOf("Racing Pedals", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!vidPidMatch && !nameMatch) continue;
                deviceIndex = i;
                deviceName = caps.szPname ?? "";
                selectedCaps = caps;
                hasCaps = true;
                found = true;
                if (StatusChanged != null)
                {
                    bool fullRange = caps.wXmin == 0 && caps.wXmax == 65535 &&
                                     caps.wYmin == 0 && caps.wYmax == 65535;
                    StatusChanged("Windows HID: найден " + deviceName +
                        " (VID/PID=" + caps.wMid.ToString("X4") + ":" + caps.wPid.ToString("X4") +
                        ", X=" + caps.wXmin + ".." + caps.wXmax +
                        ", Y=" + caps.wYmin + ".." + caps.wYmax +
                        ", осей=" + caps.wNumAxes +
                        ", диапазон 16 бит=" + (fullRange ? "да" : "нет") +
                        ", идентификация=" + (vidPidMatch ? "VID/PID" : "имя") + ")");
                }
                break;
            }
            if (!found)
            {
                if (StatusChanged != null) StatusChanged("Windows HID: устройство Racing Pedals (VID/PID 1EAF:5710) не найдено; другой контроллер не выбирается");
                return;
            }
            running = true;
            thread = new Thread(Poll);
            thread.IsBackground = true;
            thread.Name = "Windows HID poll";
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            Thread local = thread;
            if (local != null && local != Thread.CurrentThread && local.IsAlive) local.Join(1000);
            thread = null;
            if (StatusChanged != null) StatusChanged("Windows HID: опрос остановлен");
        }

        void Poll()
        {
            while (running)
            {
                JoyInfoEx info = new JoyInfoEx();
                info.dwSize = (uint)Marshal.SizeOf(typeof(JoyInfoEx));
                info.dwFlags = JoyReturnAll;
                uint result = JoyGetPosEx(deviceIndex, ref info);
                if (result == 0 && running && SampleReceived != null)
                {
                    HostHidSample sample = new HostHidSample();
                    sample.HostTicks = Stopwatch.GetTimestamp();
                    sample.HostUtc = DateTime.UtcNow;
                    sample.X = (int)info.dwXpos;
                    sample.Y = (int)info.dwYpos;
                    sample.Device = deviceName;
                    SampleReceived(sample);
                }
                Thread.Sleep(50);
            }
        }
    }

    // Источник для тестов и синтетического режима без физического контроллера.
    public sealed class ManualHidSource : IHidSource
    {
        public event Action<HostHidSample> SampleReceived;
        public event Action<string> StatusChanged;

        public bool IsRunning { get; private set; }

        public void Start()
        {
            IsRunning = true;
            if (StatusChanged != null) StatusChanged("HID: синтетический источник включён");
        }

        public void Stop()
        {
            IsRunning = false;
            if (StatusChanged != null) StatusChanged("HID: синтетический источник выключен");
        }

        public void Emit(int x, int y, long ticks, DateTime utc)
        {
            if (!IsRunning || SampleReceived == null) return;
            HostHidSample sample = new HostHidSample();
            sample.X = x;
            sample.Y = y;
            sample.HostTicks = ticks;
            sample.HostUtc = utc;
            sample.Device = "SYNTHETIC";
            SampleReceived(sample);
        }
    }
}
