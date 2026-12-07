using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace RacingPedals.Diagnostics.Core
{
    // Неблокирующий чтение CDC streams. Все строки обрабатываются в отдельном
    // потоке; неполная строка остаётся в буфере до завершающего '\n'.
    public sealed class TelemetryReader
    {
        const int CommandTimeoutMs = 1200;
        const int MaxGetAttempts = 3;

        public const string SupportedProtocol = "2.0.0";

        readonly ITransport transport;
        readonly ChannelStats[] channels;
        readonly StringBuilder partial = new StringBuilder();
        bool discardingLongLine;  // R7/L2: строка >4096 отбрасывается целиком до '\n'
        Thread thread;
        volatile bool running;
        int pending; // 0 — нет, 1 — GET, 2 — DIAG ON, 3 — DIAG OFF
        long pendingSince;
        int getAttempts;
        volatile bool diagEnabled;
        volatile bool autoDiag;
        // E10: совместимость подтверждается только DATA с proto=2.0.0 и axmax=65535.
        // До этого DIAG/DIAGSTAT не применяются (fail-closed).
        volatile bool compatible;

        public event Action<DiagFrame> FrameReceived;
        public event Action<string> MalformedLine;
        public event Action<string> OtherLine;
        public event Action<DiagnosticsConfig> ConfigReceived;
        public event Action<string, bool> CommandResult;
        public event Action<string> Failure;
        public event Action<string> Disconnected;
        public event Action Incompatible;

        public TelemetryReader(ITransport transport, ChannelStats[] channels)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            if (channels == null || channels.Length != 2) throw new ArgumentException("channels");
            this.transport = transport;
            this.channels = channels;
            autoDiag = true;
        }

        public ChannelStats[] Channels { get { return channels; } }
        public bool DiagEnabled { get { return diagEnabled; } }
        public bool AutoDiag { get { return autoDiag; } set { autoDiag = value; } }
        public bool IsRunning { get { return running; } }

        // E13.3: идентификатор поколения подключения (задаётся DeviceSession).
        // Каждое событие, порождённое этим ридером, несёт его поколение, что
        // позволяет источнику гарантированно отклонять запоздалые события
        // предыдущего подключения (Q5).
        public int Generation { get; set; }

        public void Start()
        {
            if (running) return;
            compatible = false;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "CDC diagnostics reader";
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            Thread local = thread;
            if (local != null && local != Thread.CurrentThread && local.IsAlive)
            {
                if (!local.Join(1500)) transport.Close();
            }
            thread = null;
        }

        public void BeginGet()
        {
            // E14.4 S2: одна команда за раз — не перезаписывать pending DIAG/GET
            // и не сбивать pendingSince параллельным запросом.
            if (pending != 0) return;
            getAttempts = 0;
            SetPending(1);
            transport.WriteLine("GET");
        }

        public void BeginDiag(bool on)
        {
            if (pending != 0) return;
            // E10: fail-closed — DIAG ON только после совместимого DATA.
            // Заблокированная команда не создаёт pending и ложный таймаут.
            if (on && !compatible) return;
            SetPending(on ? 2 : 3);
            transport.WriteLine(on ? "DIAG ON" : "DIAG OFF");
            if (!on) diagEnabled = false;
        }

        void SetPending(int value)
        {
            pending = value;
            pendingSince = Stopwatch.GetTimestamp();
        }

        void Loop()
        {
            byte[] buffer = new byte[4096];
            try
            {
                while (running)
                {
                    if (!transport.IsOpen) throw new IOException("CDC соединение закрыто");
                    int n = transport.Read(buffer, 0, buffer.Length);
                    if (n > 0)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            byte b = buffer[i];
                            if (b == (byte)'\n')
                            {
                                if (discardingLongLine)
                                {
                                    discardingLongLine = false;
                                    partial.Length = 0;
                                }
                                else
                                {
                                    string line = partial.ToString().TrimEnd('\r');
                                    partial.Length = 0;
                                    if (line.Length > 0) ProcessLine(line);
                                }
                            }
                            else if (b != (byte)'\r' && !discardingLongLine)
                            {
                                partial.Append((char)b);
                                if (partial.Length > 4096)
                                {
                                    discardingLongLine = true;
                                    partial.Length = 0;
                                }
                            }
                        }
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                    CheckTimeout();
                }
            }
            catch (Exception e)
            {
                if (running && Disconnected != null) Disconnected(e.Message);
            }
            finally
            {
                running = false;
                compatible = false;
            }
        }

        void CheckTimeout()
        {
            int current = pending;
            if (current == 0) return;
            double elapsedMs = (Stopwatch.GetTimestamp() - pendingSince) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < CommandTimeoutMs) return;
            if (current == 1)
            {
                getAttempts++;
                if (getAttempts < MaxGetAttempts)
                {
                    pendingSince = Stopwatch.GetTimestamp();
                    transport.WriteLine("GET");
                }
                else
                {
                    pending = 0;
                    if (Failure != null) Failure("Нет корректного ответа на GET");
                }
            }
            else
            {
                pending = 0;
                if (Failure != null) Failure("Нет ответа на команду DIAG");
            }
        }

        void SafeCallback(string name, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                // Ошибка обработчика приложения не должна маскироваться под потерю связи с контроллером.
                if (Failure != null) Failure("Ошибка обработчика " + name + ": " + ex.Message);
            }
        }

        void ProcessLine(string line)
        {
            int channelIndex;
            if (DiagParser.IsDiagnosticLine(line))
            {
                // E10: fail-closed — до подтверждения совместимого DATA
                // (proto + axmax=65535) DIAG/DIAGSTAT не применяются.
                if (!compatible) return;
                DiagFrame frame;
                string error;
                if (DiagParser.TryParse(line, out frame, out error))
                {
                    long ticks = Stopwatch.GetTimestamp();
                    DateTime utc = DateTime.UtcNow;
                    channelIndex = ChannelUtil.Index(frame.Channel);
                    channels[channelIndex].Process(frame, ticks, utc);
                    if (FrameReceived != null) SafeCallback("FrameReceived", () => FrameReceived(frame));
                }
                else
                {
                    if (MalformedLine != null) SafeCallback("MalformedLine", () => MalformedLine(line + " — " + error));
                }
                return;
            }
            if (line.StartsWith("DATA ", StringComparison.Ordinal))
            {
                DiagnosticsConfig config;
                string error;
                if (!DiagnosticsConfig.TryParseLive(line, out config, out error))
                {
                    compatible = false;
                    if (Failure != null) Failure("Повреждённый ответ DATA: " + error);
                    if (pending == 1)
                    {
                        getAttempts++;
                        if (getAttempts < MaxGetAttempts) BeginGetRetry();
                        else { pending = 0; if (Failure != null) Failure("GET: слишком много повреждённых ответов"); }
                    }
                    return;
                }
                if (config.ProtocolVersion != SupportedProtocol)
                {
                    compatible = false;
                    pending = 0;
                    if (Incompatible != null) SafeCallback("Incompatible", () => Incompatible());
                    if (Failure != null) Failure("Несовместимый протокол: " + config.ProtocolVersion);
                    return;
                }
                // E10: проверка диапазона оси до применения телеметрии.
                if (config.Axmax != DiagnosticsConfig.AxisMax)
                {
                    compatible = false;
                    pending = 0;
                    if (Incompatible != null) SafeCallback("Incompatible", () => Incompatible());
                    if (Failure != null) Failure("Несовместимый диапазон оси: axmax=" +
                        (config.Axmax < 0 ? "—" : config.Axmax.ToString()));
                    return;
                }
                compatible = true;
                pending = 0;
                if (ConfigReceived != null) SafeCallback("ConfigReceived", () => ConfigReceived(config));
                // E14.4 S2: DIAG ON один раз на включение — повторный DATA (GET)
                // не должен сбрасывать seq/drop посреди потока и записи (DIA-02).
                if (autoDiag && !diagEnabled) BeginDiag(true);
                return;
            }
            if (line == "OK")
            {
                int current = pending;
                pending = 0;
                if (current == 2)
                {
                    diagEnabled = true;
                    if (CommandResult != null) SafeCallback("CommandResult", () => CommandResult("DIAG ON: OK", true));
                }
                else if (current == 3)
                {
                    diagEnabled = false;
                    if (CommandResult != null) SafeCallback("CommandResult", () => CommandResult("DIAG OFF: OK", true));
                }
                else if (CommandResult != null) SafeCallback("CommandResult", () => CommandResult("OK", true));
                return;
            }
            if (line.StartsWith("ERR", StringComparison.Ordinal))
            {
                pending = 0;
                if (CommandResult != null) SafeCallback("CommandResult", () => CommandResult(line, false));
                return;
            }
            if (OtherLine != null) SafeCallback("OtherLine", () => OtherLine(line));
        }

        void BeginGetRetry()
        {
            pendingSince = Stopwatch.GetTimestamp();
            transport.WriteLine("GET");
        }
    }

    // Сессия подключения: подключение, проверка протокола, DIAG ON/OFF,
    // обработка обрыва и автоматическое повторное подключение.
    public sealed class DeviceSession
    {
        readonly ChannelStats[] channels = { new ChannelStats(PedalChannel.Brake),
                                             new ChannelStats(PedalChannel.Throttle) };
        readonly object sync = new object();
        readonly Func<string, ITransport> transportFactory;
        volatile bool wanted;
        volatile bool reconnectScheduled;
        volatile int generation;
        ITransport transport;
        TelemetryReader reader;
        volatile string portName;

        public DeviceSession()
            : this(null)
        {
        }

        // E13.3: фабрика транспорта (по умолчанию реальный SerialTransport).
        // Позволяет интеграционным тестам подавать MemoryTransport и проверять
        // реальный путь StartRecording/поколений без физического COM-порта.
        internal DeviceSession(Func<string, ITransport> transportFactory)
        {
            this.transportFactory = transportFactory ?? (name =>
            {
                SerialTransport serial = new SerialTransport(name);
                serial.Open();
                return serial;
            });
        }

        // E13.3: поколение текущего подключения. Растёт при каждом Attempt.
        public int CurrentGeneration { get { return Thread.VolatileRead(ref generation); } }
        // E13.3: общий замок состояния подключения. Гейт live-записи берёт его
        // на время финальной проверки и запуска CsvRecorder, чтобы изменение
        // поколения/состояния не могло произойти между проверкой и стартом.
        public object GateSync { get { return sync; } }

        public event Action<int, DiagFrame> FrameReceived;
        public event Action<int, string> MalformedLine;
        public event Action<int, string> OtherLine;
        public event Action<int, DiagnosticsConfig> ConfigReceived;
        public event Action<int, string, bool> CommandResult;
        public event Action<int, string> Failure;
        public event Action<int, string> Disconnected;
        public event Action<int, string> Connected;
        public event Action<int, string> Reconnecting;
        public event Action<int> Incompatible;

        public ChannelStats[] Channels { get { return channels; } }
        public bool IsConnected { get { return reader != null && reader.IsRunning; } }
        public bool DiagEnabled { get { return reader != null && reader.DiagEnabled; } }
        public string PortName { get { return portName; } }

        public void Connect(string name)
        {
            Stop();
            wanted = true;
            portName = name;
            Attempt(name);
        }

        public void Stop()
        {
            wanted = false;
            TelemetryReader localReader;
            ITransport localTransport;
            lock (sync)
            {
                localReader = reader;
                localTransport = transport;
                reader = null;
                transport = null;
            }
            if (localReader != null) localReader.Stop();
            if (localTransport != null) localTransport.Close();
            lock (sync)
            {
                foreach (ChannelStats stats in channels) stats.Reset();
            }
        }

        public void SendDiagCommand(bool on)
        {
            TelemetryReader local = reader;
            if (local != null && local.IsRunning) local.BeginDiag(on);
        }

        public void RequestConfig()
        {
            TelemetryReader local = reader;
            if (local != null && local.IsRunning) local.BeginGet();
        }

        void Attempt(string name)
        {
            if (!wanted) return;
            ITransport opened = null;
            try
            {
                opened = transportFactory(name);
            }
            catch (Exception e)
            {
                if (opened != null) opened.Dispose();
                if (Failure != null) Failure(CurrentGeneration, "Порт недоступен: " + e.Message);
                ScheduleReconnect(name);
                return;
            }

            TelemetryReader fresh = new TelemetryReader(opened, channels);
            int gen;
            lock (sync)
            {
                if (!wanted)
                {
                    fresh.Stop();
                    opened.Dispose();
                    return;
                }
                gen = Interlocked.Increment(ref generation);
                fresh.Generation = gen;
                transport = opened;
                reader = fresh;
                foreach (ChannelStats stats in channels) stats.Reset();
            }
            int g = gen;
            fresh.FrameReceived += f => { if (FrameReceived != null) FrameReceived(g, f); };
            fresh.MalformedLine += l => { if (MalformedLine != null) MalformedLine(g, l); };
            fresh.OtherLine += l => { if (OtherLine != null) OtherLine(g, l); };
            fresh.ConfigReceived += c => { if (ConfigReceived != null) ConfigReceived(g, c); };
            fresh.CommandResult += (text, ok) => { if (CommandResult != null) CommandResult(g, text, ok); };
            fresh.Failure += m => { if (Failure != null) Failure(g, m); };
            fresh.Incompatible += () => { if (Incompatible != null) Incompatible(g); };
            fresh.Disconnected += m => ReaderDisconnected(g, name, m);

            try
            {
                fresh.Start();
                fresh.BeginGet();
            }
            catch (Exception e)
            {
                // E14.4 S2 (DIA-03): сбой первого GET (порт отвалился между Open и
                // WriteLine) не должен уходить необработанным в вызывающий поток.
                lock (sync)
                {
                    if (ReferenceEquals(reader, fresh)) { reader = null; transport = null; }
                }
                try { fresh.Stop(); } catch { }
                try { opened.Dispose(); } catch { }
                if (Failure != null) Failure(g, "Ошибка первого запроса GET: " + e.Message);
                ScheduleReconnect(name);
                return;
            }
            if (Connected != null) Connected(g, name);
        }

        void ReaderDisconnected(int generation, string name, string reason)
        {
            TelemetryReader localReader;
            ITransport localTransport;
            lock (sync)
            {
                // E14.4 S2 (DIA-03): отключение старой эпохи не трогает новую сессию.
                if (reader == null || reader.Generation != generation) return;
                localReader = reader;
                localTransport = transport;
                reader = null;
                transport = null;
            }
            if (localReader != null) localReader.Stop();
            if (localTransport != null) localTransport.Close();
            if (Disconnected != null) Disconnected(generation, reason);
            ScheduleReconnect(name);
        }

        void ScheduleReconnect(string name)
        {
            if (!wanted || reconnectScheduled) return;
            reconnectScheduled = true;
            // E14.4 S2 (DIA-03): reconnect только для того же намерения —
            // ручное подключение за время задержки отменяет запланированную попытку.
            int scheduledGeneration = Thread.VolatileRead(ref generation);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(900);
                reconnectScheduled = false;
                if (!wanted || portName != name || Thread.VolatileRead(ref generation) != scheduledGeneration) return;
                if (Reconnecting != null) Reconnecting(Thread.VolatileRead(ref generation), name);
                Attempt(name);
            });
        }
    }
}
