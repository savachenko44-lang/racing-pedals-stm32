using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RacingPedals.Diagnostics.Core
{
    public enum PedalChannel { Brake = 0, Throttle = 1 }

    public enum FrameKind { Sample = 0, ValidityLoss = 1 }

    public static class ChannelUtil
    {
        public static PedalChannel Parse(char value)
        {
            if (value == 'T') return PedalChannel.Throttle;
            return PedalChannel.Brake;
        }

        public static char Name(PedalChannel channel)
        {
            return channel == PedalChannel.Throttle ? 'T' : 'B';
        }

        public static int Index(PedalChannel channel)
        {
            return channel == PedalChannel.Throttle ? 1 : 0;
        }

        public static string Title(PedalChannel channel)
        {
            return channel == PedalChannel.Throttle ? "Газ (T)" : "Тормоз (B)";
        }
    }

    // Один диагностический кадр. Все числа хранятся в исходном виде:
    // int32_t / uint32_t / uint16_t без пересчёта и округления.
    public sealed class DiagFrame
    {
        public PedalChannel Channel;
        public FrameKind Kind;
        public uint Seq;
        public uint TimestampMs;
        public int Raw;
        public int Median;
        public int Filtered;
        public uint Hid;
        public bool Valid;
        public bool Accepted;
        public bool MedianUsed;
        public bool FilteredUsed;
        public uint Drop;
        public uint Rev;  // E14.2: ревизия эффективной конфигурации в момент измерения
        // R5 (E14.2): счётчики DIAGSTAT (обязательны в живом кадре).
        public uint NoReady;
        public uint Perr;
        public uint Rej;
        public uint V2i;
        public uint Maxgap;

        public long HostTicks;
        public DateTime HostUtc;
        public ulong UnwrappedTimeMs;
        public int MissingSincePrevious;

        public bool IsSample { get { return Kind == FrameKind.Sample; } }

        public DiagFrame Copy()
        {
            DiagFrame other = new DiagFrame();
            other.Channel = Channel;
            other.Kind = Kind;
            other.Seq = Seq;
            other.TimestampMs = TimestampMs;
            other.Raw = Raw;
            other.Median = Median;
            other.Filtered = Filtered;
            other.Hid = Hid;
            other.Valid = Valid;
            other.Accepted = Accepted;
            other.MedianUsed = MedianUsed;
            other.FilteredUsed = FilteredUsed;
            other.Drop = Drop;
            other.Rev = Rev;
            other.NoReady = NoReady;
            other.Perr = Perr;
            other.Rej = Rej;
            other.V2i = V2i;
            other.Maxgap = Maxgap;
            other.HostTicks = HostTicks;
            other.HostUtc = HostUtc;
            other.UnwrappedTimeMs = UnwrappedTimeMs;
            other.MissingSincePrevious = MissingSincePrevious;
            return other;
        }
    }

    public static class DiagParser
    {
        public static bool TryParse(string line, out DiagFrame frame, out string error)
        {
            frame = null;
            error = null;
            if (string.IsNullOrEmpty(line))
            {
                error = "пустая строка";
                return false;
            }
            line = line.TrimEnd('\r');
            string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                error = "нет токенов";
                return false;
            }
            bool status;
            if (parts[0] == "DIAG") status = false;
            else if (parts[0] == "DIAGSTAT") status = true;
            else
            {
                error = "не диагностическая строка";
                return false;
            }

            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0)
                {
                    error = "поле без '=': " + parts[i];
                    return false;
                }
                string key = parts[i].Substring(0, eq);
                if (fields.ContainsKey(key))
                {
                    error = "дублирующееся поле: " + key;
                    return false;
                }
                fields[key] = parts[i].Substring(eq + 1);
            }

            string channelText, seqText, timeText, validText, dropText, revText;
            if (!fields.TryGetValue("ch", out channelText) || channelText.Length != 1 ||
                (channelText != "B" && channelText != "T"))
            {
                error = "неверное поле ch";
                return false;
            }
            uint seq, timestamp, drop, rev;
            bool valid;
            if (!fields.TryGetValue("seq", out seqText) || !TryUInt(seqText, out seq))
            {
                error = "неверное поле seq";
                return false;
            }
            if (!fields.TryGetValue("t", out timeText) || !TryUInt(timeText, out timestamp))
            {
                error = "неверное поле t";
                return false;
            }
            if (!fields.TryGetValue("valid", out validText) || !TryFlag(validText, out valid))
            {
                error = "неверное поле valid";
                return false;
            }
            if (!fields.TryGetValue("drop", out dropText) || !TryUInt(dropText, out drop))
            {
                error = "неверное поле drop";
                return false;
            }
            if (!fields.TryGetValue("rev", out revText) || !TryUInt(revText, out rev))
            {
                error = "неверное поле rev";
                return false;
            }

            uint[] statusCounters = null;
            if (status)
            {
                string[] forbidden = { "raw", "med", "fil", "hid", "acc", "mused", "fused" };
                foreach (string key in forbidden)
                {
                    if (fields.ContainsKey(key))
                    {
                        error = "DIAGSTAT содержит поле измерения: " + key;
                        return false;
                    }
                }
                // R5: DIAGSTAT обязан иметь valid=0 и обязательные счётчики.
                if (valid)
                {
                    error = "DIAGSTAT с valid=1";
                    return false;
                }
                string cntText;
                uint noReady, perr, rej, v2i, maxgap;
                if (!fields.TryGetValue("noReady", out cntText) || !TryUInt(cntText, out noReady) ||
                    !fields.TryGetValue("perr", out cntText) || !TryUInt(cntText, out perr) ||
                    !fields.TryGetValue("rej", out cntText) || !TryUInt(cntText, out rej) ||
                    !fields.TryGetValue("v2i", out cntText) || !TryUInt(cntText, out v2i) ||
                    !fields.TryGetValue("maxgap", out cntText) || !TryUInt(cntText, out maxgap))
                {
                    error = "DIAGSTAT без обязательных счётчиков";
                    return false;
                }
                // Значения кладутся в результат ниже через временные поля кадра.
                // (храним в локальных переменных через замыкание ниже невозможно —
                // записываем в result после создания)
                // Сохраняем во временных полях result через отдельную ветку ниже.
                // См. заполнение после создания result.
                statusCounters = new uint[] { noReady, perr, rej, v2i, maxgap };
            }

            DiagFrame result = new DiagFrame();
            result.Channel = ChannelUtil.Parse(channelText[0]);
            result.Kind = status ? FrameKind.ValidityLoss : FrameKind.Sample;
            result.Seq = seq;
            result.TimestampMs = timestamp;
            result.Valid = status ? false : valid;
            result.Drop = drop;
            result.Rev = rev;
            if (statusCounters != null)
            {
                result.NoReady = statusCounters[0];
                result.Perr = statusCounters[1];
                result.Rej = statusCounters[2];
                result.V2i = statusCounters[3];
                result.Maxgap = statusCounters[4];
            }

            if (!status)
            {
                int raw, med, fil;
                uint hid;
                bool acc, mused, fused;
                string rawText, medText, filText, hidText, accText, musedText, fusedText;
                if (!fields.TryGetValue("raw", out rawText) || !TryInt(rawText, out raw) ||
                    !fields.TryGetValue("med", out medText) || !TryInt(medText, out med) ||
                    !fields.TryGetValue("fil", out filText) || !TryInt(filText, out fil) ||
                    !fields.TryGetValue("hid", out hidText) || !TryUInt(hidText, out hid) || hid > 65535 ||
                    !fields.TryGetValue("acc", out accText) || !TryFlag(accText, out acc) ||
                    !fields.TryGetValue("mused", out musedText) || !TryFlag(musedText, out mused) ||
                    !fields.TryGetValue("fused", out fusedText) || !TryFlag(fusedText, out fused))
                {
                    error = "неполный или повреждённый кадр DIAG";
                    return false;
                }
                result.Raw = raw;
                result.Median = med;
                result.Filtered = fil;
                result.Hid = hid;
                result.Accepted = acc;
                result.MedianUsed = mused;
                result.FilteredUsed = fused;
            }
            frame = result;
            return true;
        }

        public static bool IsDiagnosticLine(string line)
        {
            return line != null && (line.StartsWith("DIAG ", StringComparison.Ordinal) ||
                                    line.StartsWith("DIAGSTAT ", StringComparison.Ordinal));
        }

        static bool TryUInt(string text, out uint value)
        {
            return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        static bool TryInt(string text, out int value)
        {
            return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        static bool TryFlag(string text, out bool value)
        {
            if (text == "0") { value = false; return true; }
            if (text == "1") { value = true; return true; }
            value = false;
            return false;
        }
    }

    // Состояние одного канала: независимая нумерация, потери, валидность,
    // переполнение uint32_t и отсутствие свежих измерений.
    public sealed class ChannelStats
    {
        public const int StaleHostMs = 500;
        public const uint MaxSequenceJump = 100000;
        public const uint MaxTimeJumpMs = 60000;

        public readonly PedalChannel Channel;
        public bool HasSequence;
        public uint LastSeq;
        public bool HasTime;
        public uint LastDeviceTimeMs;
        public ulong UnwrappedTimeMs;
        public bool HasDrop;
        public uint LastDrop;
        public bool Valid;
        public long LastMeasurementHostTicks;
        public DateTime LastMeasurementHostUtc;
        public long LastFrameHostTicks;
        public DateTime LastFrameHostUtc;
        public int Frames;
        public int MeasurementFrames;
        public int StatusFrames;
        public int MissingMeasurements;
        public int ReportedDropTotal;
        public int DropResets;
        public int SequenceResets;
        public int DuplicateFrames;
        public int ValidityLossEvents;
        public int BackwardTimeJumps;
        public int TimeResets;
        public int RateHz;

        readonly List<long> recentTicks = new List<long>();

        public ChannelStats(PedalChannel channel)
        {
            Channel = channel;
        }

        public void Reset()
        {
            HasSequence = false;
            LastSeq = 0;
            HasTime = false;
            LastDeviceTimeMs = 0;
            UnwrappedTimeMs = 0;
            HasDrop = false;
            LastDrop = 0;
            Valid = false;
            LastMeasurementHostTicks = 0;
            LastMeasurementHostUtc = DateTime.MinValue;
            LastFrameHostTicks = 0;
            LastFrameHostUtc = DateTime.MinValue;
            Frames = 0;
            MeasurementFrames = 0;
            StatusFrames = 0;
            MissingMeasurements = 0;
            ReportedDropTotal = 0;
            DropResets = 0;
            SequenceResets = 0;
            DuplicateFrames = 0;
            ValidityLossEvents = 0;
            BackwardTimeJumps = 0;
            TimeResets = 0;
            RateHz = 0;
            recentTicks.Clear();
        }

        readonly object sync = new object();

        public object Sync { get { return sync; } }

        public void Process(DiagFrame frame, long hostTicks, DateTime hostUtc)
        {
            lock (sync) ProcessLocked(frame, hostTicks, hostUtc);
        }

        void ProcessLocked(DiagFrame frame, long hostTicks, DateTime hostUtc)
        {
            Frames++;
            LastFrameHostTicks = hostTicks;
            LastFrameHostUtc = hostUtc;
            frame.HostTicks = hostTicks;
            frame.HostUtc = hostUtc;

            if (!HasDrop)
            {
                HasDrop = true;
                LastDrop = frame.Drop;
            }
            else
            {
                uint dropDelta = unchecked(frame.Drop - LastDrop);
                if (frame.Drop < LastDrop) DropResets++;
                else if (dropDelta < MaxSequenceJump) ReportedDropTotal += (int)dropDelta;
                LastDrop = frame.Drop;
            }

            if (!HasTime)
            {
                HasTime = true;
                LastDeviceTimeMs = frame.TimestampMs;
                UnwrappedTimeMs = frame.TimestampMs;
            }
            else
            {
                uint delta = unchecked(frame.TimestampMs - LastDeviceTimeMs);
                if (delta <= MaxTimeJumpMs)
                    UnwrappedTimeMs += delta;
                else if (delta > uint.MaxValue - MaxTimeJumpMs)
                {
                    //Sudden backwards jump that is not a 32-bit wraparound.
                    BackwardTimeJumps++;
                    UnwrappedTimeMs = frame.TimestampMs;
                }
                else
                {
                    //Large forward jump: new timeline after reconnect/reset.
                    TimeResets++;
                    UnwrappedTimeMs = frame.TimestampMs;
                }
                LastDeviceTimeMs = frame.TimestampMs;
            }
            frame.UnwrappedTimeMs = UnwrappedTimeMs;

            int missingThisFrame = 0;
            if (!HasSequence)
            {
                HasSequence = true;
                LastSeq = frame.Seq;
            }
            else if (frame.Seq == LastSeq)
            {
                DuplicateFrames++;
            }
            else
            {
                uint delta = unchecked(frame.Seq - LastSeq);
                if (delta > 0 && delta < MaxSequenceJump)
                {
                    long missing = delta - 1L;
                    missingThisFrame = missing > int.MaxValue ? int.MaxValue : (int)missing;
                    MissingMeasurements += missingThisFrame;
                }
                else
                {
                    SequenceResets++;
                }
                LastSeq = frame.Seq;
            }

            frame.MissingSincePrevious = 0;
            if (frame.IsSample)
            {
                MeasurementFrames++;
                Valid = frame.Valid;
                LastMeasurementHostTicks = hostTicks;
                LastMeasurementHostUtc = hostUtc;
                frame.MissingSincePrevious = missingThisFrame;
                recentTicks.Add(hostTicks);
                TrimRecent(hostTicks);
                RateHz = recentTicks.Count;
            }
            else
            {
                StatusFrames++;
                ValidityLossEvents++;
                Valid = false;
            }
        }

        void TrimRecent(long nowTicks)
        {
            long cutoff = nowTicks - StopwatchTicksPerSecond;
            while (recentTicks.Count > 0 && recentTicks[0] < cutoff) recentTicks.RemoveAt(0);
        }

        public static long StopwatchTicksPerSecond { get { return System.Diagnostics.Stopwatch.Frequency; } }

        public bool HasFreshMeasurement(long nowTicks)
        {
            if (!HasSequence || LastMeasurementHostTicks == 0) return false;
            double ms = (nowTicks - LastMeasurementHostTicks) * 1000.0 / StopwatchTicksPerSecond;
            return ms >= -1.0 && ms <= StaleHostMs;
        }

        public bool MeasurementIsStale(long nowTicks)
        {
            return !HasFreshMeasurement(nowTicks);
        }
    }

    public static class ChannelRate
    {
        public static int Measure(List<long> ticks, long nowTicks)
        {
            long cutoff = nowTicks - ChannelStats.StopwatchTicksPerSecond;
            while (ticks.Count > 0 && ticks[0] < cutoff) ticks.RemoveAt(0);
            return ticks.Count;
        }
    }

    // Конфигурация педалей из ответа DATA. Используется только для чтения
    // и сохранения в CSV; команды записи настроек в Diagnostics отсутствуют.
    public sealed class DiagnosticsConfig
    {
        public const int AxisMax = 65535;
        public string RawLine;
        public string FirmwareVersion;
        public string ProtocolVersion;
        public int Axmax = -1;
        public int ZeroB, SpanB, DeadzoneB, CurveB;
        public int ZeroT, SpanT, DeadzoneT, CurveT;
        public int[] PointsB, PointsT;
        public bool ValidB, ValidT;
        // E14.2 (§2.1): снимок калибровки/журнала из DATA (только чтение).
        public int CalApi = -1, Saved = -1, Known = -1, MaxKnown = -1, Gen = -1, Flash = -1;
        public uint Rev;
        public int SavedZeroB, SavedSpanB, SavedZeroT, SavedSpanT;
        // R5: полные поля живого снимка.
        public int Cs = -1;
        public int RawB, RawT, AxB, AxT;
        public uint RejB, RejT;
        public bool HasQA;
        public uint Q, A;
        // Зеркальные константы прошивки (PedalStorage::RawLimit/MinSpan/MaxSpan).
        public const int RawLimitMirror = 8000000;
        public const int MinSpanMirror = 1000;
        public const int MaxSpanMirror = 10000000;

        // E14.2 (§2.1/§3 шаг 4): TryParse — толерантный разбор для CSV-метаданных
        // (старые файлы config_raw без новых полей продолжают загружаться);
        // TryParseLive — строгий живой DATA с обязательным снимком.
        public static bool TryParse(string line, out DiagnosticsConfig config, out string error)
        {
            return TryParseInternal(line, false, out config, out error);
        }

        public static bool TryParseLive(string line, out DiagnosticsConfig config, out string error)
        {
            return TryParseInternal(line, true, out config, out error);
        }

        static bool TryParseInternal(string line, bool requireSnapshot, out DiagnosticsConfig config, out string error)
        {
            config = null;
            error = null;
            if (line == null || !line.StartsWith("DATA ", StringComparison.Ordinal))
            {
                error = "ожидался ответ DATA";
                return false;
            }
            Dictionary<string, string> fields = ParseFields(line.Substring(5));
            if (fields == null)
            {
                error = "дублирующиеся поля DATA или токен без '='";
                return false;
            }
            string ver, proto;
            if (!fields.TryGetValue("ver", out ver) || !IsVersion(ver) ||
                !fields.TryGetValue("proto", out proto) || !IsVersion(proto))
            {
                error = "отсутствуют или повреждены ver/proto";
                return false;
            }
            DiagnosticsConfig result = new DiagnosticsConfig();
            result.RawLine = line;
            result.FirmwareVersion = ver;
            result.ProtocolVersion = proto;
            // E10: необязательное поле axmax; -1, если отсутствует.
            TryInt(fields, "axmax", out result.Axmax);
            if (!TryInt(fields, "zB", out result.ZeroB) || !TryInt(fields, "sB", out result.SpanB) ||
                !TryInt(fields, "dB", out result.DeadzoneB) || !TryInt(fields, "cB", out result.CurveB) ||
                !TryInt(fields, "zT", out result.ZeroT) || !TryInt(fields, "sT", out result.SpanT) ||
                !TryInt(fields, "dT", out result.DeadzoneT) || !TryInt(fields, "cT", out result.CurveT))
            {
                error = "неполные поля конфигурации";
                return false;
            }
            if (!TryPoints(fields, "customB", out result.PointsB) ||
                !TryPoints(fields, "customT", out result.PointsT))
            {
                error = "неверные точки кривых";
                return false;
            }
            int vB, vT;
            if (!TryInt(fields, "validB", out vB) || !TryInt(fields, "validT", out vT) ||
                (vB != 0 && vB != 1) || (vT != 0 && vT != 1))
            {
                error = "неверное поле валидности";
                return false;
            }
            result.ValidB = vB == 1;
            result.ValidT = vT == 1;
            // R5: в живом снимке обязательны также raw/ax/rej обеих педалей.
            TryInt(fields, "rawB", out result.RawB);
            TryInt(fields, "rawT", out result.RawT);
            TryInt(fields, "axB", out result.AxB);
            TryInt(fields, "axT", out result.AxT);
            TryUInt(fields, "rejB", out result.RejB);
            TryUInt(fields, "rejT", out result.RejT);
            TryInt(fields, "cs", out result.Cs);
            bool hasQ = fields.ContainsKey("q");
            bool hasA = fields.ContainsKey("a");
            result.HasQA = hasQ && hasA;
            uint qaQ = 0, qaA = 0;
            bool qaOk = (!hasQ && !hasA) ||
                (hasQ && hasA && TryUInt(fields, "q", out qaQ) && TryUInt(fields, "a", out qaA));
            result.Q = qaQ; result.A = qaA;
            // E14.2 (§2.1): строгий снимок — calapi/saved/known/maxknown/gen/
            // flash/rev и saved-пары; saved=0 требует нулевых масок.
            if (requireSnapshot)
            {
                long topB = (long)result.ZeroB + result.SpanB;
                long topT = (long)result.ZeroT + result.SpanT;
                bool sumsOk = topB > -RawLimitMirror && topB < RawLimitMirror &&
                              topT > -RawLimitMirror && topT < RawLimitMirror;
                if (!TryInt(fields, "calapi", out result.CalApi) || result.CalApi != 1 ||
                    !TryInt(fields, "saved", out result.Saved) || (result.Saved != 0 && result.Saved != 1) ||
                    !TryInt(fields, "known", out result.Known) || result.Known < 0 || result.Known > 3 ||
                    !TryInt(fields, "maxknown", out result.MaxKnown) || result.MaxKnown < 0 || result.MaxKnown > 3 ||
                    !TryInt(fields, "gen", out result.Gen) || result.Gen < 0 || result.Gen > 65535 ||
                    !TryInt(fields, "flash", out result.Flash) || (result.Flash != 0 && result.Flash != 1) ||
                    !TryUInt(fields, "rev", out result.Rev) ||
                    (result.Saved == 0 && (result.Known != 0 || result.MaxKnown != 0 || result.Gen != 0)) ||
                    !TryInt(fields, "szB", out result.SavedZeroB) ||
                    !TryInt(fields, "ssB", out result.SavedSpanB) ||
                    !TryInt(fields, "szT", out result.SavedZeroT) ||
                    !TryInt(fields, "ssT", out result.SavedSpanT) ||
                    !TryInt(fields, "cs", out result.Cs) || result.Cs < 0 || result.Cs > 2 ||
                    !TryInt(fields, "axmax", out result.Axmax) ||
                    (result.Cs == 1 && result.Saved != 1) ||
                    !qaOk || !sumsOk ||
                    !fields.ContainsKey("rawB") || !fields.ContainsKey("rawT") ||
                    !fields.ContainsKey("axB") || !fields.ContainsKey("axT") ||
                    !fields.ContainsKey("rejB") || !fields.ContainsKey("rejT"))
                {
                    error = "неполный или повреждённый снимок DATA";
                    return false;
                }
                long topSB = (long)result.SavedZeroB + result.SavedSpanB;
                long topST = (long)result.SavedZeroT + result.SavedSpanT;
                // M5 (reaudit): saved=0 требует заводской saved-базы обеих педалей.
                if (result.Saved == 0 &&
                    !(result.SavedZeroB == 0 && result.SavedSpanB == 1500000 &&
                      result.SavedZeroT == 0 && result.SavedSpanT == 450000))
                {
                    error = "saved=0 с незаводской saved-базой";
                    return false;
                }
                if (!(topSB > -RawLimitMirror && topSB < RawLimitMirror &&
                      topST > -RawLimitMirror && topST < RawLimitMirror) ||
                    result.SavedSpanB < MinSpanMirror || result.SavedSpanB > MaxSpanMirror ||
                    result.SavedSpanT < MinSpanMirror || result.SavedSpanT > MaxSpanMirror ||
                    result.SpanB < MinSpanMirror || result.SpanB > MaxSpanMirror ||
                    result.SpanT < MinSpanMirror || result.SpanT > MaxSpanMirror)
                {
                    error = "недостижимые суммы zero+span в снимке DATA";
                    return false;
                }
            }
            else
            {
                // CSV/синтетика: поля снимка необязательны (старые файлы), но
                // если присутствуют — заполняем для последующей логики.
                TryInt(fields, "calapi", out result.CalApi);
                TryInt(fields, "saved", out result.Saved);
                TryInt(fields, "known", out result.Known);
                TryInt(fields, "maxknown", out result.MaxKnown);
                TryInt(fields, "gen", out result.Gen);
                TryInt(fields, "flash", out result.Flash);
                TryUInt(fields, "rev", out result.Rev);
                TryInt(fields, "szB", out result.SavedZeroB);
                TryInt(fields, "ssB", out result.SavedSpanB);
                TryInt(fields, "szT", out result.SavedZeroT);
                TryInt(fields, "ssT", out result.SavedSpanT);
            }
            config = result;
            return true;
        }

        public static Dictionary<string, string> ParseFields(string payload)
        {
            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string token in payload.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq <= 0) return null;  // R5: токен без '=' — повреждённая строка
                string key = token.Substring(0, eq);
                if (fields.ContainsKey(key)) return null;
                fields[key] = token.Substring(eq + 1);
            }
            return fields;
        }

        static bool TryInt(Dictionary<string, string> fields, string key, out int value)
        {
            value = 0;
            string text;
            return fields.TryGetValue(key, out text) &&
                int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        static bool TryUInt(Dictionary<string, string> fields, string key, out uint value)
        {
            value = 0;
            string text;
            return fields.TryGetValue(key, out text) &&
                uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        static bool TryPoints(Dictionary<string, string> fields, string key, out int[] points)
        {
            points = null;
            string text;
            if (!fields.TryGetValue(key, out text)) return false;
            string[] parts = text.Split(',');
            if (parts.Length != 9) return false;
            int[] result = new int[9];
            for (int i = 0; i < 9; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out result[i])) return false;
                if (result[i] < 0 || result[i] > 65535) return false; // E10: 16-bit axes
            }
            points = result;
            return true;
        }

        public static bool IsVersion(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            string[] parts = value.Split('.');
            if (parts.Length < 2 || parts.Length > 3) return false;
            uint number;
            foreach (string part in parts)
                if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return false;
            return true;
        }
    }

    public sealed class SessionInfo
    {
        public string Id;
        public DateTime StartUtc;
        public string Port;
        public string Host;
        public string ToolVersion;
        public bool Synthetic;
        // E14.4 S2: происхождение записи для шапки CSV (источник/поколение сессии).
        public string Source;
        public int Generation;

        public static SessionInfo Create(string port, bool synthetic)
        {
            return Create(port, synthetic, -1);
        }

        public static SessionInfo Create(string port, bool synthetic, int generation)
        {
            SessionInfo info = new SessionInfo();
            info.Id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);
            info.StartUtc = DateTime.UtcNow;
            info.Port = port;
            info.Host = Environment.MachineName;
            info.ToolVersion = "1.0.0";
            info.Synthetic = synthetic;
            info.Source = synthetic ? "Synthetic" : "Live";
            info.Generation = generation;
            return info;
        }
    }

    public sealed class HostHidSample
    {
        public long HostTicks;
        public DateTime HostUtc;
        public int X;
        public int Y;
        public string Device;
    }

    public sealed class LogEvent
    {
        public DateTime TimeUtc;
        public string Text;

        public LogEvent(string text)
        {
            TimeUtc = DateTime.UtcNow;
            Text = text;
        }
    }

    public static class FormatUtil
    {
        public static string Utc(DateTime value)
        {
            return value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
        }

        public static string Int(int value) { return value.ToString(CultureInfo.InvariantCulture); }
        public static string UInt(uint value) { return value.ToString(CultureInfo.InvariantCulture); }
        public static string ULong(ulong value) { return value.ToString(CultureInfo.InvariantCulture); }
        public static string Long(long value) { return value.ToString(CultureInfo.InvariantCulture); }
    }
}
