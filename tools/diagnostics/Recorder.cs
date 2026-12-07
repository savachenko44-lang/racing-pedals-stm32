using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace RacingPedals.Diagnostics.Core
{
    public enum CsvRecordKind { Frame, HostHid, Event }

    sealed class CsvItem
    {
        public CsvRecordKind Kind;
        public DiagFrame Frame;
        public HostHidSample Hid;
        public LogEvent Event;
    }

    // Запись ведётся отдельным потоком и получает кадры напрямую от потока CDC.
    // Отрисовка интерфейса не участвует в сохранении и не может потерять кадр.
    public sealed class CsvRecorder
    {
        readonly BlockingCollection<CsvItem> queue = new BlockingCollection<CsvItem>(500000);
        readonly SessionInfo info;
        readonly DiagnosticsConfig config;
        readonly string path;
        // E14.4 S3: запись идёт в partialPath; целевой файл появляется только
        // после успешной публикации (чистый writer, нет потерь, ≥1 валидный SAMPLE).
        readonly string partialPath;
        readonly int[] framesByChannel = new int[2];
        readonly int[] measurementsByChannel = new int[2];
        readonly int[] statusByChannel = new int[2];
        readonly int[] missingByChannel = new int[2];
        Thread writer;
        volatile bool active;
        volatile bool finishing;
        volatile bool completed;
        volatile bool finishTimedOut;
        volatile bool writerDone;
        int writtenFrames, writtenHid, writtenEvents;
        int validSamples;
        volatile bool published;
        int droppedItems;
        volatile string lastError;
        internal volatile int WriteDelayMs;
        internal volatile bool SimulateWriteError;

        public CsvRecorder(string path, SessionInfo info, DiagnosticsConfig config)
        {
            this.path = path;
            this.partialPath = path + ".partial";
            this.info = info;
            this.config = config;
        }

        // E14.4 S2: привязка рекордера к поколению источника; int.MinValue = не привязан
        // (внешняя установка рекордера в тестах привязывается к первому кадру).
        public int Generation = int.MinValue;

        public uint ConfigRev { get { return config == null ? uint.MaxValue : config.Rev; } }

        public bool IsActive { get { return active; } }
        public bool IsFinishing { get { return finishing && !writerDone; } }
        public bool IsCompleted { get { return completed && writerDone; } }
        public bool FinishTimedOut { get { return finishTimedOut; } }
        public string Path { get { return path; } }
        public int WrittenFrames { get { return writtenFrames; } }
        public int WrittenValidSamples { get { return validSamples; } }
        public bool IsPublished { get { return published; } }
        public bool IsWriterDone { get { return writerDone; } }
        public int WrittenHidSamples { get { return writtenHid; } }
        public int WrittenEvents { get { return writtenEvents; } }
        public int DroppedItems { get { return droppedItems; } }
        public string LastError { get { return lastError; } }

        public void Start()
        {
            if (active) throw new InvalidOperationException("Запись уже активна");
            if (finishing && !writerDone) throw new InvalidOperationException("Предыдущая запись ещё завершается");
            // E14.4 S3: stream принадлежит writer'у; при отказе заголовка/flush
            // handle освобождается здесь, исключение уходит вызывающему (DIA-06).
            StreamWriter stream = null;
            try
            {
                stream = new StreamWriter(partialPath, false, new UTF8Encoding(false));
                WriteHeader(stream);
                stream.Flush();
            }
            catch
            {
                if (stream != null) { try { stream.Dispose(); } catch { } }
                throw;
            }
            completed = false;
            finishTimedOut = false;
            writerDone = false;
            published = false;
            lastError = null;
            writer = new Thread(() => WriteLoop(stream));
            writer.IsBackground = true;
            writer.Name = "Diagnostics CSV writer";
            active = true;
            writer.Start();
        }

        void Enqueue(CsvItem item)
        {
            if (!active || item == null) return;
            try
            {
                if (!queue.TryAdd(item, 0))
                    Interlocked.Increment(ref droppedItems);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref droppedItems);
            }
        }

        public void EnqueueFrame(DiagFrame frame)
        {
            if (!active || frame == null) return;
            CsvItem item = new CsvItem();
            item.Kind = CsvRecordKind.Frame;
            item.Frame = frame.Copy();
            Enqueue(item);
        }

        public void EnqueueHid(HostHidSample sample)
        {
            if (!active || sample == null) return;
            CsvItem item = new CsvItem();
            item.Kind = CsvRecordKind.HostHid;
            item.Hid = sample;
            Enqueue(item);
        }

        public void EnqueueEvent(LogEvent entry)
        {
            if (!active || entry == null) return;
            CsvItem item = new CsvItem();
            item.Kind = CsvRecordKind.Event;
            item.Event = entry;
            Enqueue(item);
        }

        public bool Finish(int timeoutMs)
        {
            if (active)
            {
                active = false;
                finishing = true;
                queue.CompleteAdding();
            }
            if (!finishing) return completed;
            if (timeoutMs < 0) timeoutMs = 0;
            bool joined = writer == null || !writer.IsAlive || writer.Join(timeoutMs);
            if (joined)
            {
                if (writerDone && droppedItems == 0 && lastError != null && lastError.StartsWith("Запись не завершена за"))
                    lastError = null;
                finishing = false;
                finishTimedOut = false;
                completed = writerDone && string.IsNullOrEmpty(lastError) && droppedItems == 0;
                return completed;
            }
            finishTimedOut = true;
            if (string.IsNullOrEmpty(lastError))
                lastError = "Запись не завершена за " + timeoutMs + " мс; файл ещё сохраняется";
            return false;
        }

        public bool Finish()
        {
            return Finish(15000);
        }

        public bool WaitForFinish(int timeoutMs)
        {
            if (!finishing) return completed;
            bool joined = writer == null || !writer.IsAlive || writer.Join(timeoutMs);
            if (joined)
            {
                if (writerDone && droppedItems == 0 && lastError != null && lastError.StartsWith("Запись не завершена за"))
                    lastError = null;
                finishing = false;
                finishTimedOut = false;
                completed = writerDone && string.IsNullOrEmpty(lastError) && droppedItems == 0;
                return completed;
            }
            finishTimedOut = true;
            if (string.IsNullOrEmpty(lastError))
                lastError = "Запись не завершена за " + timeoutMs + " мс; файл ещё сохраняется";
            return false;
        }

        void WriteHeader(StreamWriter stream)
        {
            stream.WriteLine("# Racing Pedals Diagnostics CSV");
            stream.WriteLine("# csv_format=1");
            stream.WriteLine("# tool_version=" + EscapeValue(info.ToolVersion));
            stream.WriteLine("# session_id=" + EscapeValue(info.Id));
            stream.WriteLine("# session_start_utc=" + FormatUtil.Utc(info.StartUtc));
            stream.WriteLine("# session_port=" + EscapeValue(info.Port ?? ""));
            stream.WriteLine("# session_host=" + EscapeValue(info.Host ?? ""));
            stream.WriteLine("# session_synthetic=" + (info.Synthetic ? "1" : "0"));
            stream.WriteLine("# session_source=" + EscapeValue(info.Source ?? (info.Synthetic ? "Synthetic" : "Live")));
            stream.WriteLine("# session_generation=" + FormatUtil.Int(info.Generation));
            string fw = config == null ? "" : config.FirmwareVersion;
            string proto = config == null ? "" : config.ProtocolVersion;
            stream.WriteLine("# firmware_version=" + EscapeValue(fw));
            stream.WriteLine("# protocol_version=" + EscapeValue(proto));
            stream.WriteLine("# config_raw=" + EscapeValue(config == null ? "" : config.RawLine));
            if (config != null)
            {
                stream.WriteLine("# config_zB=" + FormatUtil.Int(config.ZeroB));
                stream.WriteLine("# config_sB=" + FormatUtil.Int(config.SpanB));
                stream.WriteLine("# config_dB=" + FormatUtil.Int(config.DeadzoneB));
                stream.WriteLine("# config_cB=" + FormatUtil.Int(config.CurveB));
                stream.WriteLine("# config_zT=" + FormatUtil.Int(config.ZeroT));
                stream.WriteLine("# config_sT=" + FormatUtil.Int(config.SpanT));
                stream.WriteLine("# config_dT=" + FormatUtil.Int(config.DeadzoneT));
                stream.WriteLine("# config_cT=" + FormatUtil.Int(config.CurveT));
                stream.WriteLine("# config_pointsB=" + EscapeValue(PointsToString(config.PointsB)));
                stream.WriteLine("# config_pointsT=" + EscapeValue(PointsToString(config.PointsT)));
                stream.WriteLine("# config_validB=" + (config.ValidB ? "1" : "0"));
                stream.WriteLine("# config_validT=" + (config.ValidT ? "1" : "0"));
                stream.WriteLine("# config_rev=" + FormatUtil.UInt(config.Rev));
            }
            stream.WriteLine("# note=HID_EST is firmware-calculated; HOST_HID_* are independent Windows HID readings with host timestamps. No physical latency claim.");
            stream.WriteLine("# note=RAW values are stored unchanged: no smoothing, interpolation or modification.");
            stream.WriteLine("RECORD,CHANNEL,SEQ,DEVICE_T_MS,UNWRAPPED_T_MS,RAW,MEDIAN,FILTERED,HID_EST,VALID,ACC,MUSED,FUSED,DROP,MISSING_SINCE_PREV,HOST_TICKS,HOST_UTC");
        }

        void WriteLoop(StreamWriter stream)
        {
            try
            {
                foreach (CsvItem item in queue.GetConsumingEnumerable())
                {
                    try
                    {
                        if (WriteDelayMs > 0) Thread.Sleep(WriteDelayMs);
                        if (SimulateWriteError) throw new IOException("Simulated write error");
                        if (item.Kind == CsvRecordKind.Frame) WriteFrame(stream, item.Frame);
                        else if (item.Kind == CsvRecordKind.HostHid) WriteHid(stream, item.Hid);
                        else WriteEvent(stream, item.Event);
                    }
                    catch (Exception e)
                    {
                        lastError = "Ошибка записи CSV: " + e.Message;
                    }
                }
                try
                {
                    stream.WriteLine("# session_end_utc=" + FormatUtil.Utc(DateTime.UtcNow));
                    for (int i = 0; i < 2; i++)
                    {
                        char ch = ChannelUtil.Name((PedalChannel)i);
                        stream.WriteLine("# total_frames_" + ch + "=" + FormatUtil.Int(framesByChannel[i]));
                        stream.WriteLine("# total_measurements_" + ch + "=" + FormatUtil.Int(measurementsByChannel[i]));
                        stream.WriteLine("# total_status_" + ch + "=" + FormatUtil.Int(statusByChannel[i]));
                        stream.WriteLine("# total_missing_" + ch + "=" + FormatUtil.Int(missingByChannel[i]));
                    }
                    stream.WriteLine("# total_host_hid=" + FormatUtil.Int(writtenHid));
                    stream.WriteLine("# total_events=" + FormatUtil.Int(writtenEvents));
                    stream.WriteLine("# dropped_queue_items=" + FormatUtil.Int(droppedItems));
                    if (!string.IsNullOrEmpty(lastError))
                        stream.WriteLine("# write_error=" + EscapeValue(lastError));
                }
                catch (Exception e)
                {
                    lastError = "Ошибка завершения CSV: " + e.Message;
                }
            }
            finally
            {
                try { stream.Flush(); } catch (Exception e) { lastError = "Ошибка flush CSV: " + e.Message; }
                try { stream.Dispose(); } catch (Exception e) { lastError = "Ошибка закрытия CSV: " + e.Message; }
                writerDone = true;
                if (droppedItems == 0 && lastError != null && lastError.StartsWith("Запись не завершена за"))
                    lastError = null;
                finishing = false;
                completed = writerDone && string.IsNullOrEmpty(lastError) && droppedItems == 0;
                // E14.4 S3: публикация — только полностью успешная запись
                // (writer чист, нет потерь очереди, ≥1 валидный SAMPLE);
                // иначе остаётся .partial, прежний целевой файл не повреждается.
                if (completed && validSamples > 0)
                {
                    try
                    {
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(partialPath, path);
                        published = true;
                    }
                    catch (Exception e)
                    {
                        lastError = "Ошибка публикации CSV: " + e.Message;
                        completed = false;
                    }
                }
            }
        }

        void WriteFrame(StreamWriter stream, DiagFrame f)
        {
            int index = ChannelUtil.Index(f.Channel);

            string record = f.IsSample ? "SAMPLE" : "VALIDITY_LOSS";
            string raw = f.IsSample ? FormatUtil.Int(f.Raw) : "";
            string med = f.IsSample ? FormatUtil.Int(f.Median) : "";
            string fil = f.IsSample ? FormatUtil.Int(f.Filtered) : "";
            string hid = f.IsSample ? FormatUtil.UInt(f.Hid) : "";
            string acc = f.IsSample ? (f.Accepted ? "1" : "0") : "";
            string mused = f.IsSample ? (f.MedianUsed ? "1" : "0") : "";
            string fused = f.IsSample ? (f.FilteredUsed ? "1" : "0") : "";
            stream.WriteLine(string.Join(",", new[] {
                record,
                ChannelUtil.Name(f.Channel).ToString(),
                FormatUtil.UInt(f.Seq),
                FormatUtil.UInt(f.TimestampMs),
                FormatUtil.ULong(f.UnwrappedTimeMs),
                raw, med, fil, hid,
                f.Valid ? "1" : "0",
                acc, mused, fused,
                FormatUtil.UInt(f.Drop),
                FormatUtil.Int(f.MissingSincePrevious),
                FormatUtil.Long(f.HostTicks),
                FormatUtil.Utc(f.HostUtc)
            }));
            // E14.4 S3: счётчики — только после успешной записи строки.
            framesByChannel[index]++;
            if (f.IsSample) measurementsByChannel[index]++;
            else statusByChannel[index]++;
            missingByChannel[index] += f.MissingSincePrevious;
            writtenFrames++;
            if (f.IsSample && f.Valid) validSamples++;
        }

        void WriteHid(StreamWriter stream, HostHidSample sample)
        {
            stream.WriteLine("HOST_HID," + FormatUtil.Long(sample.HostTicks) + "," +
                FormatUtil.Utc(sample.HostUtc) + "," + FormatUtil.Int(sample.X) + "," +
                FormatUtil.Int(sample.Y) + "," + Csv.Escape(sample.Device ?? ""));
            writtenHid++;
        }

        void WriteEvent(StreamWriter stream, LogEvent entry)
        {
            stream.WriteLine("EVENT," + FormatUtil.Utc(entry.TimeUtc) + "," + Csv.Escape(entry.Text));
            writtenEvents++;
        }

        static string PointsToString(int[] points)
        {
            if (points == null) return "";
            StringBuilder result = new StringBuilder();
            for (int i = 0; i < points.Length; i++)
            {
                if (i > 0) result.Append(',');
                result.Append(FormatUtil.Int(points[i]));
            }
            return result.ToString();
        }

        internal static string EscapeValue(string value)
        {
            return Csv.Escape(value);
        }
    }

    public sealed class SessionData
    {
        public readonly Dictionary<string, string> Metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly List<DiagFrame> Frames = new List<DiagFrame>();
        public readonly List<HostHidSample> HidSamples = new List<HostHidSample>();
        public readonly List<LogEvent> Events = new List<LogEvent>();
        public string FirmwareVersion;
        public string ProtocolVersion;
        public string ConfigRaw;
        // E10: старые 10-битные CSV E9.6 (config_raw с axmax != 65535) не
  // интерпретируются молча как 16-битные.
        public bool Legacy10Bit;
        // E10: разрядность HID не определена (нет/повреждены метаданные axmax).
        public bool HidRangeUnknown;
        // E14.4 S4: число отброшенных при чтении строк и признак неполной записи
        // (нет footer session_end_utc или есть отброшенные строки).
        public int BadRows;
        public bool Incomplete;

        public string Get(string key)
        {
            string value;
            return Metadata.TryGetValue(key, out value) ? value : "";
        }
    }

    public static class Csv
    {
        public static string Escape(string value)
        {
            if (value == null) return "";
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        public static string[] Split(string line)
        {
            List<string> result = new List<string>();
            StringBuilder current = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                        else quoted = false;
                    }
                    else current.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { result.Add(current.ToString()); current.Length = 0; }
                else current.Append(c);
            }
            result.Add(current.ToString());
            return result.ToArray();
        }
    }

    public static class CsvPlayback
    {
        public static SessionData Load(string path)
        {
            SessionData data = new SessionData();
            int badRows = 0;
            using (StreamReader reader = new StreamReader(path, Encoding.UTF8, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#", StringComparison.Ordinal))
                    {
                        string meta = line.Substring(1).TrimStart(' ');
                        int eq = meta.IndexOf('=');
                        if (eq > 0) data.Metadata[meta.Substring(0, eq)] = Unquote(meta.Substring(eq + 1));
                        continue;
                    }
                    string[] columns = Csv.Split(line);
                    if (columns.Length == 0) continue;
                    if (columns[0] == "RECORD") continue; // заголовок столбцов writer'а
                    if (columns[0] == "SAMPLE" || columns[0] == "VALIDITY_LOSS")
                    {
                        DiagFrame frame = ParseFrame(columns);
                        if (frame != null) data.Frames.Add(frame); else badRows++;
                    }
                    else if (columns[0] == "HOST_HID")
                    {
                        bool ok = false;
                        HostHidSample sample = new HostHidSample();
                        long ticks;
                        int x, y;
                        DateTime utc;
                        if (columns.Length >= 5 &&
                            long.TryParse(columns[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks) &&
                            int.TryParse(columns[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
                            int.TryParse(columns[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out y) &&
                            ParseUtc(columns[2], out utc))
                        {
                            sample.HostTicks = ticks;
                            sample.HostUtc = utc;
                            sample.X = x;
                            sample.Y = y;
                            sample.Device = columns.Length > 5 ? Unquote(columns[5]) : "";
                            data.HidSamples.Add(sample);
                            ok = true;
                        }
                        if (!ok) badRows++;
                    }
                    else if (columns[0] == "EVENT")
                    {
                        DateTime utc;
                        if (columns.Length >= 3 && ParseUtc(columns[1], out utc))
                        {
                            LogEvent entry = new LogEvent(Unquote(columns[2]));
                            entry.TimeUtc = utc;
                            data.Events.Add(entry);
                        }
                        else badRows++;
                    }
                    else badRows++;
                }
            }
            data.FirmwareVersion = data.Get("firmware_version");
            data.ProtocolVersion = data.Get("protocol_version");
            data.ConfigRaw = data.Get("config_raw");
            bool bits16, bits10;
            DetectHidRange(data.ConfigRaw, out bits16, out bits10);
            data.Legacy10Bit = bits10;
            data.HidRangeUnknown = !bits16 && !bits10;
            // E14.4 S4: шкала HID и монотонность UnwrappedTimeMs в пределах канала;
            // нарушители исключаются и считаются, RAW остальных строк не изменяется.
            uint maxHid = data.Legacy10Bit ? 1023u : 65535u;
            List<DiagFrame> accepted = new List<DiagFrame>();
            bool[] hasLast = new bool[2];
            ulong[] lastTime = new ulong[2];
            foreach (DiagFrame frame in data.Frames)
            {
                if (!data.HidRangeUnknown && frame.IsSample && frame.Hid > maxHid) { badRows++; continue; }
                int idx = ChannelUtil.Index(frame.Channel);
                if (hasLast[idx] && frame.UnwrappedTimeMs < lastTime[idx]) { badRows++; continue; }
                hasLast[idx] = true; lastTime[idx] = frame.UnwrappedTimeMs;
                accepted.Add(frame);
            }
            data.Frames.Clear();
            data.Frames.AddRange(accepted);
            bool footerSeen = data.Metadata.ContainsKey("session_end_utc");
            data.BadRows = badRows;
            data.Incomplete = !footerSeen || badRows > 0;
            return data;
        }

        // E10: 16 бит только при axmax=65535, 10 бит только при axmax=1023.
        // Отсутствующие, пустые, повреждённые, неподдерживаемые и
        // противоречивые значения → Unknown (без молчаливой интерпретации).
        static void DetectHidRange(string configRaw, out bool bits16, out bool bits10)
        {
            bits16 = false;
            bits10 = false;
            if (string.IsNullOrEmpty(configRaw)) return;
            bool found = false;
            foreach (string token in configRaw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!token.StartsWith("axmax=", StringComparison.Ordinal)) continue;
                if (found) { bits16 = false; bits10 = false; return; } // conflicting duplicates
                found = true;
                string text = token.Substring(6);
                int ax;
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ax)) return;
                if (ax == 65535) bits16 = true;
                else if (ax == 1023) bits10 = true;
                // любое другое значение остаётся Unknown
            }
        }

        static DiagFrame ParseFrame(string[] c)
        {
            if (c.Length < 17) return null;
            DiagFrame frame = new DiagFrame();
            frame.Kind = c[0] == "SAMPLE" ? FrameKind.Sample : FrameKind.ValidityLoss;
            // E14.4 S4: строгие канал и флаги; битая строка — null (считается вызывающим).
            if (c[1] != "B" && c[1] != "T") return null;
            frame.Channel = ChannelUtil.Parse(c[1][0]);
            uint seq, t, hid, drop;
            ulong unwrapped;
            int raw, med, fil, missing;
            long ticks;
            DateTime utc;
            if (!uint.TryParse(c[2], NumberStyles.None, CultureInfo.InvariantCulture, out seq) ||
                !uint.TryParse(c[3], NumberStyles.None, CultureInfo.InvariantCulture, out t) ||
                !ulong.TryParse(c[4], NumberStyles.None, CultureInfo.InvariantCulture, out unwrapped) ||
                !long.TryParse(c[15], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks) ||
                !ParseUtc(c[16], out utc)) return null;
            frame.Seq = seq;
            frame.TimestampMs = t;
            frame.UnwrappedTimeMs = unwrapped;
            frame.HostTicks = ticks;
            frame.HostUtc = utc;
            if (c[9] != "0" && c[9] != "1") return null;
            if (!uint.TryParse(c[13], NumberStyles.None, CultureInfo.InvariantCulture, out drop) ||
                !int.TryParse(c[14], NumberStyles.Integer, CultureInfo.InvariantCulture, out missing)) return null;
            frame.Valid = c[9] == "1";
            frame.Drop = drop;
            frame.MissingSincePrevious = missing;
            if (frame.IsSample)
            {
                if ((c[10] != "0" && c[10] != "1") || (c[11] != "0" && c[11] != "1") || (c[12] != "0" && c[12] != "1")) return null;
                if (!int.TryParse(c[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out raw) ||
                    !int.TryParse(c[6], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out med) ||
                    !int.TryParse(c[7], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out fil) ||
                    !uint.TryParse(c[8], NumberStyles.None, CultureInfo.InvariantCulture, out hid)) return null;
                frame.Raw = raw;
                frame.Median = med;
                frame.Filtered = fil;
                frame.Hid = hid;
                frame.Accepted = c[10] == "1";
                frame.MedianUsed = c[11] == "1";
                frame.FilteredUsed = c[12] == "1";
            }
            return frame;
        }

        static bool ParseUtc(string text, out DateTime value)
        {
            return DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss.fffffff'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value);
        }

        static string Unquote(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                return value.Substring(1, value.Length - 2).Replace("\"\"", "\"");
            return value;
        }
    }
}
