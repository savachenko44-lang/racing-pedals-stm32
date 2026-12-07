using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Text;
using System.Threading;

namespace RacingPedals.Diagnostics.Core
{
    public interface ITransport : IDisposable
    {
        string Name { get; }
        bool IsOpen { get; }
        int Read(byte[] buffer, int offset, int count);
        void WriteLine(string line);
        void Close();
    }

    // Реальное CDC-соединение. Чтение вызывается только потоком TelemetryReader,
    // поэтому ожидание данных в порту никогда не блокирует отрисовку интерфейса.
    public sealed class SerialTransport : ITransport
    {
        readonly SerialPort port;

        public SerialTransport(string name)
        {
            port = new SerialPort(name, 115200);
            port.ReadTimeout = 5;
            port.WriteTimeout = 200;
            port.DtrEnable = true;
            port.RtsEnable = true;
        }

        public string Name { get { return port.PortName; } }
        public bool IsOpen { get { return port.IsOpen; } }

        public void Open()
        {
            port.Open();
            try
            {
                port.DiscardInBuffer();
                port.DiscardOutBuffer();
            }
            catch
            {
                // E14.4 S2 (DIA-03): частично открытый порт не должен утекать.
                Close();
                try { port.Dispose(); } catch { }
                throw;
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return port.BaseStream.Read(buffer, offset, count);
            }
            catch (TimeoutException)
            {
                return 0;
            }
        }

        public void WriteLine(string line)
        {
            port.WriteLine(line);
        }

        public void Close()
        {
            try { if (port.IsOpen) port.Close(); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            Close();
            try { port.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    // Транспорт для тестов и синтетического режима.Данные подаются порциями,
    // как в реальном CDC; неполная строка не считается кадром.
    public sealed class MemoryTransport : ITransport
    {
        readonly Queue<byte> incoming = new Queue<byte>();
        readonly List<string> sent = new List<string>();
        volatile bool open;
        readonly object sync = new object();
        readonly string name;

        public MemoryTransport(string name)
        {
            this.name = name;
            open = true;
        }

        public string Name { get { return name; } }
        public bool IsOpen { get { return open; } }

        public List<string> SentLines
        {
            get { lock (sync) return new List<string>(sent); }
        }

        public void Feed(string text)
        {
            lock (sync)
            {
                foreach (char c in text) incoming.Enqueue((byte)c);
                Monitor.PulseAll(sync);
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (sync)
            {
                if (incoming.Count == 0) return 0;
                int n = Math.Min(count, incoming.Count);
                for (int i = 0; i < n; i++) buffer[offset + i] = incoming.Dequeue();
                return n;
            }
        }

        public void WriteLine(string line)
        {
            lock (sync) sent.Add(line);
        }

        public void Disconnect()
        {
            lock (sync) { open = false; Monitor.PulseAll(sync); }
        }

        public void Reconnect()
        {
            lock (sync) { open = true; Monitor.PulseAll(sync); }
        }

        public void Close() { Disconnect(); }

        public void Dispose() { Close(); }
    }

    public static class SyntheticFeed
    {
        // Синтетические DIAG-строки: 80 измерений на канал, 160 кадров/с суммарно.
        // med/fil/hid здесь — модельные значения только для отображения и тестов;
        // это не алгоритм прошивки и не предложение новой фильтрации.
        public static List<string> Generate(int framesPerChannel, uint firstSeq, uint firstTimestamp,
            double stepMs, int seed, bool includeStatus)
        {
            List<string> lines = new List<string>();
            Random random = new Random(seed);
            int[] previous = new int[2];
            uint[] seq = { firstSeq, firstSeq };
            uint now = firstTimestamp;
            for (int i = 0; i < framesPerChannel; i++)
            {
                for (int c = 0; c < 2; c++)
                {
                    char ch = c == 0 ? 'B' : 'T';
                    int baseValue = c == 0 ? -400 : 60;
                    int swing = c == 0 ? 3000 : 2200;
                    double phase = i * 0.05 + c * 0.7;
                    int raw = baseValue + (int)(swing * (0.5 + 0.5 * Math.Sin(phase))) + random.Next(-9, 10);
                    int med = (previous[c] * 2 + raw) / 3;
                    int fil = (previous[c] + med) / 2;
                    previous[c] = fil;
                    // E10: синтетический HID_EST использует полный диапазон 0..65535.
                    uint hid = (uint)Math.Max(0, Math.Min(65535,
                        (int)((raw - baseValue) * 65535.0 / swing)));
                    if (includeStatus && i > 0 && i % 97 == 0 && c == 1)
                    {
                        lines.Add("DIAGSTAT ch=" + ch + " seq=" + seq[c] + " t=" + now +
                            " valid=0 drop=" + (i / 50) +
                            " noReady=0 perr=0 rej=0 v2i=0 maxgap=13 rev=7");
                    }
                    else
                    {
                        lines.Add("DIAG ch=" + ch + " seq=" + seq[c] + " t=" + now +
                            " raw=" + raw + " med=" + med + " fil=" + fil + " hid=" + hid +
                            " valid=1 acc=1 mused=1 fused=1 drop=" + (i / 50) + " rev=7");
                        seq[c]++;
                    }
                    now = unchecked(now + (uint)Math.Round(stepMs / 2.0));
                }
            }
            return lines;
        }

        // Поток в реальном времени для демонстрационного режима интерфейса.
        public static void Run(MemoryTransport transport, double framesPerSecond, int seconds, int seed)
        {
            int framesPerChannel = (int)(framesPerSecond * seconds / 2.0);
            List<string> lines = Generate(framesPerChannel, 1, 1000, 1000.0 / framesPerSecond, seed, true);
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < lines.Count; i++)
            {
                double due = (i + 1) / framesPerSecond;
                while (watch.Elapsed.TotalSeconds < due) Thread.Sleep(1);
                transport.Feed(lines[i] + "\n");
            }
        }
    }
}
