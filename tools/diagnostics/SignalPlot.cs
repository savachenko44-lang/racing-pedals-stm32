using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using RacingPedals.Diagnostics.Core;

namespace RacingPedals.Diagnostics.UI
{
    // Инженерный график: четыре линии с независимым масштабом по значению,
    // прореживание только при отрисовке, масштабирование колесом мыши,
    // панорамирование перетаскиванием и zoom по выделенному участку.
    public sealed class SignalPlot : Control
    {
        public static readonly Color[] LineColors = {
            Color.FromArgb(90, 90, 90),
            Color.FromArgb(0, 90, 200),
            Color.FromArgb(0, 145, 70),
            Color.FromArgb(190, 40, 40)
        };

        public SignalPlot()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            UpdateStyles();
        }

        readonly bool[] visible = { true, true, true, true };
        double viewStart, viewEnd;
        bool hasView;
        bool autoFollow = true;
        bool selecting;
        int selectStart, selectEnd;
        int panStartX;
        double panStart;

        public ChannelSeries Series { get; set; }
        public bool PercentMode { get; set; }
        public bool FixedPercentScale { get; set; }
        // E10: верхняя граница HID_EST (65535 для новых записей, 1023 для старых 10-битных CSV).
        public int HidMax = 65535;
        // E10: false — разрядность HID не определена (нет/повреждены метаданные);
        // HID_EST не переводится в проценты молча.
        public bool HidScaleValid = true;
        public DiagnosticsConfig Config { get; set; }

        public bool[] VisibleLines { get { return visible; } }

        public double ValueFor(SamplePoint point, SignalLine line)
        {
            if (!PercentMode) return SignalValue.Get(point, line);
            if (line == SignalLine.Hid)
            {
                if (!HidScaleValid) return point.Hid;
                return point.Hid * 100.0 / HidMax;
            }
            int zero = 0;
            int span = 0;
            bool hasCal = false;
            if (Config != null && Series != null)
            {
                if (Series.Channel == PedalChannel.Brake) { zero = Config.ZeroB; span = Config.SpanB; hasCal = true; }
                else { zero = Config.ZeroT; span = Config.SpanT; hasCal = true; }
            }
            if (!hasCal || span == 0) return SignalValue.Get(point, line);
            return ((double)SignalValue.Get(point, line) - zero) * 100.0 / span;
        }

        // E10: параметры отрисовки HID. При неизвестной разрядности линия
        // HID не рисуется (в том числе на процентной шкале).
        public bool HidDrawInfo(out double min, out double max)
        {
            min = 0;
            max = PercentMode ? 100 : HidMax;
            return HidScaleValid;
        }

        public void Fit()
        {
            SamplePoint[] points = Series == null ? new SamplePoint[0] : Series.Snapshot();
            bool hasData;
            double[] range = PlotMath.VisibleRange(points, out hasData);
            viewStart = range[0];
            viewEnd = range[1];
            hasView = hasData;
            autoFollow = true;
            Invalidate();
        }

        public string RangeText()
        {
            if (!hasView) return "нет данных";
            double dataStart = 0;
            SamplePoint[] points = Series == null ? new SamplePoint[0] : Series.Snapshot();
            if (points.Length > 0) dataStart = points[0].TimeMs;
            double s0 = (viewStart - dataStart) / 1000.0;
            double s1 = (viewEnd - dataStart) / 1000.0;
            return s0.ToString("0.0", CultureInfo.InvariantCulture) + " … " +
                s1.ToString("0.0", CultureInfo.InvariantCulture) + " с";
        }

        public bool AutoFitIfNeeded()
        {
            SamplePoint[] points = Series == null ? new SamplePoint[0] : Series.Snapshot();
            bool hasData;
            double[] full = PlotMath.VisibleRange(points, out hasData);
            if (!hasData) return false;
            if (!hasView || autoFollow)
            {
                viewStart = full[0];
                viewEnd = full[1];
                hasView = true;
                return true;
            }
            return false;
        }

        public bool HasView { get { return hasView; } }
        public bool AutoFollow { get { return autoFollow; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Color.White);
            Rectangle area = ClientRectangle;
            int left = 54, right = 46, top = 18, bottom = 28;
            Rectangle plot = new Rectangle(left, top,
                Math.Max(1, area.Width - left - right), Math.Max(1, area.Height - top - bottom));
            using (Pen grid = new Pen(Color.FromArgb(225, 225, 225)))
            using (Pen border = new Pen(Color.FromArgb(120, 120, 120)))
            using (Font font = new Font(FontFamily.GenericSansSerif, 8f))
            using (Brush text = new SolidBrush(Color.FromArgb(40, 40, 40)))
            {
                g.DrawRectangle(border, plot);
                for (int i = 0; i <= 4; i++)
                {
                    int y = plot.Top + plot.Height * i / 4;
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                }
                for (int i = 0; i <= 4; i++)
                {
                    int x = plot.Left + plot.Width * i / 4;
                    g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
                }

                SamplePoint[] points = Series == null ? new SamplePoint[0] : Series.Snapshot();
                bool hasData;
                double[] full = PlotMath.VisibleRange(points, out hasData);
                if (!hasData)
                {
                    g.DrawString("Нет измерений", font, text, plot.Left + 8, plot.Top + 8);
                    return;
                }
                if (!hasView || autoFollow)
                {
                    viewStart = full[0];
                    viewEnd = full[1];
                    hasView = true;
                }
                double start = viewStart;
                double end = viewEnd;
                if (end <= start) end = start + 1;
                double dataStartMs = full[0];

                for (int i = 0; i <= 4; i++)
                {
                    double t = start + (end - start) * i / 4.0;
                    double sec = (t - dataStartMs) / 1000.0;
                    string label = sec.ToString("0.0", CultureInfo.InvariantCulture) + "s";
                    int x = plot.Left + plot.Width * i / 4;
                    SizeF sz = g.MeasureString(label, font);
                    int lx = x - (int)(sz.Width / 2);
                    if (lx < plot.Left) lx = plot.Left;
                    if (lx + sz.Width > plot.Right) lx = plot.Right - (int)sz.Width;
                    g.DrawString(label, font, text, lx, plot.Bottom + 4);
                }

                // RAW/Median/Filtered — общая шкала, HID — отдельная фиксированная 0..HidMax
                // и только при известной разрядности.
                double commonMin, commonMax;
                bool hasCommon = GetCommonRange(points, start, end, out commonMin, out commonMax);
                double hidMinDummy, hidMaxDummy;
                bool hidScaleOk = HidDrawInfo(out hidMinDummy, out hidMaxDummy);
                bool hasHid = visible[3] && hidScaleOk && HasHidData(points, start, end);
                if (hasCommon)
                {
                    g.DrawString(commonMax.ToString("0.###", CultureInfo.InvariantCulture), font, text, 2, plot.Top - 2);
                    g.DrawString(commonMin.ToString("0.###", CultureInfo.InvariantCulture), font, text, 2, plot.Bottom - 10);
                }
                if (hasHid)
                {
                    string hidMax = PercentMode ? "100%" : HidMax.ToString(CultureInfo.InvariantCulture);
                    string hidMin = PercentMode ? "0%" : "0";
                    using (Brush hidText = new SolidBrush(LineColors[3]))
                    {
                        g.DrawString(hidMax, font, hidText, plot.Right + 2, plot.Top - 2);
                        g.DrawString(hidMin, font, hidText, plot.Right + 2, plot.Bottom - 10);
                    }
                }

                for (int line = 0; line < 4; line++)
                {
                    if (!visible[line]) continue;
                    SignalLine signal = (SignalLine)line;
                    bool isHid = signal == SignalLine.Hid;
                    double min, max;
                    if (isHid)
                    {
                        min = 0; max = PercentMode ? 100 : HidMax;
                        if (!hasHid) continue;
                    }
                    else
                    {
                        if (!hasCommon) continue;
                        min = commonMin; max = commonMax;
                    }
                    DrawBucket[] buckets = PlotMath.BuildBuckets(points, signal, start, end,
                        Math.Max(2, plot.Width * 2), ValueFor);
                    if (buckets.Length == 0) continue;
                    using (Pen pen = new Pen(LineColors[line]))
                    {
                        int lastX = -1, lastY = -1;
                        foreach (DrawBucket bucket in buckets)
                        {
                            int x = plot.Left + (int)((bucket.TimeMs - start) / (end - start) * plot.Width);
                            if (x < plot.Left) x = plot.Left;
                            if (x > plot.Right) x = plot.Right;
                            int yMin = ValueToY(bucket.Min, min, max, plot);
                            int yMax = ValueToY(bucket.Max, min, max, plot);
                            int yAvg = ValueToY(bucket.Average, min, max, plot);
                            if (lastX >= 0)
                            {
                                g.DrawLine(pen, lastX, lastY, x, yAvg);
                                if (Math.Abs(yMin - yMax) > 1) g.DrawLine(pen, x, yMin, x, yMax);
                            }
                            lastX = x;
                            lastY = yAvg;
                        }
                    }
                }

                int labelX = plot.Left + 4;
                for (int line = 0; line < 4; line++)
                {
                    string name = LineName((SignalLine)line);
                    string label = name;
                    if (line < 3)
                    {
                        if (PercentMode) label = name + " [%]";
                        else if (hasCommon) label = name + " [общая]";
                    }
                    else
                    {
                        label = !HidScaleValid
                            ? name + " [шкала не определена]"
                            : name + (PercentMode ? " [0..100%]" : " [0.." + HidMax.ToString(CultureInfo.InvariantCulture) + "]");
                    }
                    Color c = visible[line] ? LineColors[line] : Color.FromArgb(150, 150, 150);
                    using (Brush b = new SolidBrush(c))
                        g.DrawString(label, font, b, labelX, plot.Top + 2);
                    labelX += 108;
                }

                foreach (DiagFrame status in Series.StatusSnapshot())
                {
                    if (status.UnwrappedTimeMs < start || status.UnwrappedTimeMs > end) continue;
                    int x = plot.Left + (int)((status.UnwrappedTimeMs - start) / (end - start) * plot.Width);
                    using (Pen marker = new Pen(Color.FromArgb(220, 60, 60)))
                        g.DrawLine(marker, x, plot.Top, x, plot.Bottom);
                }

                if (selecting && selectEnd != selectStart)
                {
                    int x1 = Math.Min(selectStart, selectEnd);
                    int x2 = Math.Max(selectStart, selectEnd);
                    using (Brush selection = new SolidBrush(Color.FromArgb(40, 0, 90, 200)))
                        g.FillRectangle(selection, x1, plot.Top, Math.Max(1, x2 - x1), plot.Height);
                }
            }
        }

        bool GetCommonRange(SamplePoint[] points, double startMs, double endMs, out double min, out double max)
        {
            min = 0;
            max = 1;
            if (PercentMode && FixedPercentScale)
            {
                min = 0;
                max = 100;
                return true;
            }
            bool found = false;
            for (int line = 0; line < 3; line++)
            {
                if (!visible[line]) continue;
                SignalLine signal = (SignalLine)line;
                double lmin, lmax;
                if (!PlotMath.GetRangeRaw(points, signal, startMs, endMs, out lmin, out lmax, ValueFor)) continue;
                if (!found) { min = lmin; max = lmax; found = true; }
                else { if (lmin < min) min = lmin; if (lmax > max) max = lmax; }
            }
            if (!found) return false;
            if (Math.Abs(max - min) < 0.000001)
            {
                double pad = PercentMode ? 1.0 : Math.Max(1.0, Math.Abs(min) * 0.01);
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

        bool HasHidData(SamplePoint[] points, double startMs, double endMs)
        {
            if (points == null) return false;
            for (int i = 0; i < points.Length; i++)
            {
                if (points[i].TimeMs < startMs || points[i].TimeMs > endMs) continue;
                return true;
            }
            return false;
        }

        static int ValueToY(double value, double min, double max, Rectangle plot)
        {
            double ratio = (value - min) / (max - min);
            if (ratio < 0) ratio = 0;
            if (ratio > 1) ratio = 1;
            return plot.Bottom - (int)(ratio * plot.Height);
        }

        static string LineName(SignalLine line)
        {
            switch (line)
            {
                case SignalLine.Raw: return "RAW";
                case SignalLine.Median: return "Med";
                case SignalLine.Filtered: return "Fil";
                default: return "HID";
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!hasView) return;
            double span = viewEnd - viewStart;
            double factor = e.Delta > 0 ? 0.8 : 1.25;
            double anchor = viewStart + (double)e.X / Math.Max(1, ClientSize.Width) * span;
            viewStart = anchor - (anchor - viewStart) * factor;
            viewEnd = anchor + (viewEnd - anchor) * factor;
            autoFollow = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!hasView) return;
            if ((ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                selecting = true;
                selectStart = selectEnd = e.X;
            }
            else
            {
                panStartX = e.X;
                panStart = viewStart;
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (selecting)
            {
                selectEnd = e.X;
                Invalidate();
            }
            else if (Capture && e.Button == MouseButtons.Left)
            {
                double span = viewEnd - viewStart;
                double delta = (double)(panStartX - e.X) / Math.Max(1, ClientSize.Width) * span;
                viewStart = panStart + delta;
                viewEnd = viewStart + span;
                autoFollow = false;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (selecting)
            {
                selecting = false;
                if (Math.Abs(selectEnd - selectStart) > 8)
                {
                    double span = viewEnd - viewStart;
                    double width = Math.Max(1, ClientSize.Width);
                    double a = viewStart + Math.Min(selectStart, selectEnd) / width * span;
                    double b = viewStart + Math.Max(selectStart, selectEnd) / width * span;
                    if (b > a) { viewStart = a; viewEnd = b; autoFollow = false; }
                }
                Capture = false;
                Invalidate();
            }
            else if (Capture)
            {
                Capture = false;
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            Fit();
        }
    }
}
