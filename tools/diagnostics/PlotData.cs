using System;
using System.Collections.Generic;

namespace RacingPedals.Diagnostics.Core
{
    public sealed class SamplePoint
    {
        public uint Seq;
        public ulong TimeMs;
        public int Raw;
        public int Median;
        public int Filtered;
        public uint Hid;
        public bool Valid;
        public bool Accepted;
        public bool MedianUsed;
        public bool FilteredUsed;
        public uint Drop;
        public int Missing;
        public DateTime HostUtc;

        public static SamplePoint From(DiagFrame frame)
        {
            SamplePoint point = new SamplePoint();
            point.Seq = frame.Seq;
            point.TimeMs = frame.UnwrappedTimeMs;
            point.Raw = frame.Raw;
            point.Median = frame.Median;
            point.Filtered = frame.Filtered;
            point.Hid = frame.Hid;
            point.Valid = frame.Valid;
            point.Accepted = frame.Accepted;
            point.MedianUsed = frame.MedianUsed;
            point.FilteredUsed = frame.FilteredUsed;
            point.Drop = frame.Drop;
            point.Missing = frame.MissingSincePrevious;
            point.HostUtc = frame.HostUtc;
            return point;
        }
    }

    public enum SignalLine { Raw, Median, Filtered, Hid }

    public static class SignalValue
    {
        public static double Get(SamplePoint point, SignalLine line)
        {
            switch (line)
            {
                case SignalLine.Raw: return point.Raw;
                case SignalLine.Median: return point.Median;
                case SignalLine.Filtered: return point.Filtered;
                default: return point.Hid;
            }
        }
    }

    // Хранилище точек графика. DIAGSTAT не создаёт точек с нулевым RAW.
    public sealed class ChannelSeries
    {
        readonly object sync = new object();
        readonly PedalChannel channel;
        readonly List<SamplePoint> points = new List<SamplePoint>();
        readonly List<DiagFrame> statusEvents = new List<DiagFrame>();

        public ChannelSeries(PedalChannel channel)
        {
            this.channel = channel;
        }

        public PedalChannel Channel { get { return channel; } }

        public int Count { get { lock (sync) return points.Count; } }
        public int StatusCount { get { lock (sync) return statusEvents.Count; } }

        public void Add(DiagFrame frame)
        {
            if (frame == null || frame.Channel != channel) return;
            lock (sync)
            {
                if (frame.IsSample) points.Add(SamplePoint.From(frame));
                else statusEvents.Add(frame.Copy());
            }
        }

        public void AddLoaded(IEnumerable<DiagFrame> frames)
        {
            lock (sync)
            {
                foreach (DiagFrame frame in frames)
                {
                    if (frame == null || frame.Channel != channel) continue;
                    if (frame.IsSample) points.Add(SamplePoint.From(frame));
                    else statusEvents.Add(frame.Copy());
                }
            }
        }

        public void Clear()
        {
            lock (sync) { points.Clear(); statusEvents.Clear(); }
        }

        public SamplePoint[] Snapshot()
        {
            lock (sync) return points.ToArray();
        }

        public DiagFrame[] StatusSnapshot()
        {
            lock (sync) return statusEvents.ToArray();
        }
    }

    // Прореживание только для отрисовки. Исходный массив точек не меняется;
    // в каждом_bucket сохраняются минимум и максимум, чтобы не потерять выбросы.
    public sealed class DrawBucket
    {
        public double TimeMs;
        public double Min;
        public double Max;
        public int Count;

        public double Average { get { return (Min + Max) / 2.0; } }
    }

    public static class PlotMath
    {
        public static DrawBucket[] BuildBuckets(SamplePoint[] points, SignalLine line,
            double startMs, double endMs, int maxBuckets)
        {
            return BuildBuckets(points, line, startMs, endMs, maxBuckets, null);
        }

        public static DrawBucket[] BuildBuckets(SamplePoint[] points, SignalLine line,
            double startMs, double endMs, int maxBuckets, Func<SamplePoint, SignalLine, double> valueSelector)
        {
            if (points == null || points.Length == 0 || maxBuckets <= 0)
                return new DrawBucket[0];
            if (endMs <= startMs) endMs = startMs + 1;
            int buckets = maxBuckets;
            List<DrawBucket> result = new List<DrawBucket>();
            double width = (endMs - startMs) / buckets;
            long first = -1, last = -1;
            for (int i = 0; i < points.Length; i++)
            {
                if (points[i].TimeMs >= startMs && first < 0) first = i;
                if (points[i].TimeMs <= endMs) last = i;
            }
            if (first < 0) return new DrawBucket[0];
            if (last < first) last = first;
            for (int i = 0; i < buckets; i++) result.Add(null);
            for (int i = (int)first; i <= (int)last; i++)
            {
                SamplePoint point = points[i];
                if (point.TimeMs < startMs || point.TimeMs > endMs) continue;
                int index = (int)((point.TimeMs - startMs) / width);
                if (index < 0) index = 0;
                if (index >= buckets) index = buckets - 1;
                double value = valueSelector != null ? valueSelector(point, line) : SignalValue.Get(point, line);
                DrawBucket bucket = result[index];
                if (bucket == null)
                {
                    bucket = new DrawBucket();
                    bucket.TimeMs = point.TimeMs;
                    bucket.Min = value;
                    bucket.Max = value;
                    bucket.Count = 1;
                    result[index] = bucket;
                }
                else
                {
                    if (value < bucket.Min) bucket.Min = value;
                    if (value > bucket.Max) bucket.Max = value;
                    bucket.Count++;
                }
            }
            DrawBucket[] compact = new DrawBucket[result.Count];
            int count = 0;
            foreach (DrawBucket bucket in result)
                if (bucket != null) compact[count++] = bucket;
            DrawBucket[] final = new DrawBucket[count];
            Array.Copy(compact, final, count);
            return final;
        }

        public static bool GetRangeRaw(SamplePoint[] points, SignalLine line,
            double startMs, double endMs, out double min, out double max)
        {
            return GetRangeRaw(points, line, startMs, endMs, out min, out max, null);
        }

        public static bool GetRangeRaw(SamplePoint[] points, SignalLine line,
            double startMs, double endMs, out double min, out double max,
            Func<SamplePoint, SignalLine, double> valueSelector)
        {
            min = 0;
            max = 1;
            bool found = false;
            if (points == null) return false;
            for (int i = 0; i < points.Length; i++)
            {
                SamplePoint point = points[i];
                if (point.TimeMs < startMs || point.TimeMs > endMs) continue;
                double value = valueSelector != null ? valueSelector(point, line) : SignalValue.Get(point, line);
                if (!found) { min = value; max = value; found = true; }
                else { if (value < min) min = value; if (value > max) max = value; }
            }
            return found;
        }

        public static bool GetRange(SamplePoint[] points, SignalLine line,
            double startMs, double endMs, out double min, out double max)
        {
            if (!GetRangeRaw(points, line, startMs, endMs, out min, out max)) return false;
            if (Math.Abs(max - min) < 0.000001)
            {
                double pad = Math.Max(1.0, Math.Abs(min) * 0.01);
                min -= pad;
                max += pad;
            }
            else
            {
                double pad = (max - min) * 0.05;
                min -= pad;
                max += pad;
            }
            return true;
        }

        public static double[] VisibleRange(SamplePoint[] points, out bool hasData)
        {
            double start = 0, end = 1;
            hasData = false;
            if (points == null || points.Length == 0) return new[] { start, end };
            foreach (SamplePoint point in points)
            {
                if (!hasData) { start = point.TimeMs; end = point.TimeMs; hasData = true; }
                else
                {
                    if (point.TimeMs < start) start = point.TimeMs;
                    if (point.TimeMs > end) end = point.TimeMs;
                }
            }
            if (end <= start) end = start + 1;
            return new[] { start, end };
        }
    }
}
