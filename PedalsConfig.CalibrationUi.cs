using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

// ============================================================
//  E13.2 (revision 2): общие визуальные компоненты окон калибровки.
//  Четыре окна (нуля/максимума × газ/тормоз) используют один каркас,
//  но сохраняют собственные автоматы состояний и транзакции.
// ============================================================
public partial class MainForm
{
    // Анти-мерцающая запись: обновляем текст/цвет только при изменении.
    static void SetTextIfChanged(Label label, string text)
    {
        if (label != null && label.Text != text) label.Text = text;
    }

    static void SetColorIfChanged(Label label, Color color)
    {
        if (label != null && label.ForeColor != color) label.ForeColor = color;
    }

    // Контейнеры с двойной буферизацией: переключение экранов не показывает
    // промежуточный фон и не «мигает» между старой и новой раскладкой.
    internal sealed class BufferedPanel : Panel
    {
        public BufferedPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.ResizeRedraw, true);
        }
    }

    internal sealed class BufferedTable : TableLayoutPanel
    {
        public BufferedTable()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.ResizeRedraw, true);
        }
    }

    // ---- Крупная стилизованная иллюстрация гоночной педали (GDI+) ----
    internal sealed class PedalArt : Control
    {
        Color accentColor = Gas;
        public Color Accent
        {
            get { return accentColor; }
            set { if (accentColor != value) { accentColor = value; Invalidate(); } }
        }

        public PedalArt()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "Педаль";
        }

        static Color Shade(Color color, float factor)
        {
            return Color.FromArgb(
                Math.Max(0, Math.Min(255, (int)Math.Round(color.R * factor))),
                Math.Max(0, Math.Min(255, (int)Math.Round(color.G * factor))),
                Math.Max(0, Math.Min(255, (int)Math.Round(color.B * factor))));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 24 || Height < 24) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float unit = Math.Min(Width / 100f, Height / 120f);
            float ox = (Width - 100f * unit) / 2f;
            float oy = (Height - 120f * unit) / 2f;
            GraphicsState state = g.Save();
            try
            {
                g.TranslateTransform(ox, oy);
                g.ScaleTransform(unit, unit);

                Color deep = Shade(accentColor, .42f);
                Color mid = Shade(accentColor, .74f);

                // Тень на полу.
                using (var shadow = new SolidBrush(Color.FromArgb(58, Color.Black)))
                    g.FillEllipse(shadow, 16, 104, 70, 11);

                // Основание с крепёжными болтами.
                var baseRect = new Rectangle(20, 95, 60, 13);
                using (var basePath = RoundedRect(baseRect, 5))
                using (var fill = new LinearGradientBrush(baseRect, mid, deep, 90f))
                using (var pen = new Pen(accentColor, 2.1f))
                {
                    g.FillPath(fill, basePath);
                    g.DrawPath(pen, basePath);
                }
                using (var bolt = new SolidBrush(Color.FromArgb(210, 235, 240, 245)))
                using (var boltPen = new Pen(Color.FromArgb(160, 10, 16, 20), 1f))
                {
                    foreach (int x in new[] { 30, 70 })
                    {
                        g.FillEllipse(bolt, x - 2.4f, 99.6f, 4.8f, 4.8f);
                        g.DrawEllipse(boltPen, x - 2.4f, 99.6f, 4.8f, 4.8f);
                    }
                }

                // Верхний кронштейн и ось.
                var bracketRect = new Rectangle(56, 9, 22, 30);
                using (var bracketPath = RoundedRect(bracketRect, 7))
                using (var fill = new LinearGradientBrush(bracketRect, Color.FromArgb(84, 96, 108), Color.FromArgb(20, 27, 33), 90f))
                using (var pen = new Pen(accentColor, 2.2f))
                {
                    g.FillPath(fill, bracketPath);
                    g.DrawPath(pen, bracketPath);
                }
                using (var pivotFill = new SolidBrush(Color.FromArgb(220, 235, 240, 245)))
                using (var pivotPen = new Pen(deep, 1.6f))
                {
                    g.FillEllipse(pivotFill, 61.5f, 15.5f, 11f, 11f);
                    g.DrawEllipse(pivotPen, 61.5f, 15.5f, 11f, 11f);
                    g.FillEllipse(pivotFill, 65.6f, 19.6f, 2.8f, 2.8f);
                }

                // Рычаг педали: тёмный металл + акцентная грань.
                using (var armPen = new Pen(Color.FromArgb(44, 54, 63), 9f))
                using (var armEdge = new Pen(mid, 2.2f))
                {
                    armPen.StartCap = armPen.EndCap = LineCap.Round;
                    armEdge.StartCap = armEdge.EndCap = LineCap.Round;
                    g.DrawLine(armPen, 67f, 24f, 48f, 65f);
                    g.DrawLine(armEdge, 64.4f, 25f, 46.2f, 64f);
                }

                // Пружина.
                using (var spring = new Pen(Color.FromArgb(175, 190, 200), 1.7f))
                {
                    spring.StartCap = spring.EndCap = LineCap.Round;
                    var pts = new[]
                    {
                        new PointF(73f, 33f), new PointF(78f, 36f), new PointF(72f, 40f),
                        new PointF(78f, 44f), new PointF(72f, 48f), new PointF(78f, 52f)
                    };
                    g.DrawLines(spring, pts);
                }

                // Площадка педали: перспективная плита с боковой толщиной.
                var side = new[]
                {
                    new PointF(24f, 59f), new PointF(68f, 50f), new PointF(78f, 86f),
                    new PointF(34f, 96f), new PointF(28f, 92f)
                };
                using (var sidePath = new GraphicsPath())
                {
                    sidePath.AddPolygon(side);
                    using (var fill = new SolidBrush(deep))
                        g.FillPath(fill, sidePath);
                }

                var pad = new[]
                {
                    new PointF(20f, 55f), new PointF(64f, 46f), new PointF(73f, 81f),
                    new PointF(29f, 91f)
                };
                using (var padPath = new GraphicsPath())
                {
                    padPath.AddPolygon(pad);
                    padPath.CloseFigure();
                    using (var fill = new LinearGradientBrush(
                        new RectangleF(18f, 44f, 58f, 50f), Shade(accentColor, 1.12f), Shade(accentColor, .55f), 60f))
                    using (var pen = new Pen(accentColor, 2.6f))
                    {
                        pen.LineJoin = LineJoin.Round;
                        g.FillPath(fill, padPath);
                        g.DrawPath(pen, padPath);
                    }
                    // Рифление площадки.
                    using (var grip = new Pen(Color.FromArgb(190, 8, 14, 18), 2.1f))
                    {
                        grip.StartCap = grip.EndCap = LineCap.Round;
                        for (int i = 0; i < 4; i++)
                        {
                            float t = .2f + i * .19f;
                            float x1 = 24f + (68f - 24f) * t;
                            float y1 = 58f + (50f - 58f) * t;
                            float x2 = 32f + (76f - 32f) * t;
                            float y2 = 93f + (84f - 93f) * t;
                            g.DrawLine(grip, x1, y1, x2, y2);
                        }
                    }
                }

                // Блик на площадке.
                using (var highlight = new Pen(Color.FromArgb(120, Color.White), 1.2f))
                {
                    highlight.StartCap = highlight.EndCap = LineCap.Round;
                    g.DrawLine(highlight, 25f, 59f, 62f, 51f);
                }
            }
            finally { g.Restore(state); }
        }
    }

    // ---- Круговой индикатор обратного отсчёта ----
    internal sealed class CountdownRing : Control
    {
        Color accentColor = Gas;
        int remainingMs, totalMs;
        bool active;
        readonly Timer anim;

        public Color Accent
        {
            get { return accentColor; }
            set { if (accentColor != value) { accentColor = value; Invalidate(); } }
        }

        public CountdownRing()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.ProgressBar;
            anim = new Timer { Interval = 50 };
            anim.Tick += (s, e) => Animate();
        }

        public void StartHold(int remaining, int total)
        {
            remainingMs = Math.Max(0, remaining);
            totalMs = total > 0 ? total : Math.Max(1, remainingMs);
            active = true;
            if (!anim.Enabled) anim.Start();
            Invalidate();
        }

        public void Reset()
        {
            if (!active && remainingMs == 0) return;
            active = false;
            remainingMs = 0;
            anim.Stop();
            Invalidate();
        }

        void Animate()
        {
            if (!active) { anim.Stop(); return; }
            if (remainingMs <= 0) { anim.Stop(); return; }
            remainingMs = Math.Max(0, remainingMs - anim.Interval);
            Invalidate();
        }

        // Геометрия кольца: строго квадратная рамка независимо от пропорций
        // контрола. Используется и отрисовкой, и регрессионным тестом.
        internal RectangleF RingBox()
        {
            float d = Math.Min(Width, Height);
            if (d < 8) return RectangleF.Empty;
            using (var g = CreateGraphics())
            {
                int thick = Math.Max(3, Pixels(g.DpiX, 11));
                int pad = Math.Max(3, Pixels(g.DpiX, 3));
                float side = Math.Max(1, d - 2 * (pad + thick / 2f));
                return new RectangleF((Width - side) / 2f - thick / 2f,
                    (Height - side) / 2f - thick / 2f, side + thick, side + thick);
            }
        }

        static string SecondsText(int ms)
        {
            double sec = ms / 1000.0;
            return sec.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU"));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 8 || Height < 8) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int d = Math.Min(Width, Height);
            int thick = Math.Max(3, Pixels(g.DpiX, 11));
            int pad = Math.Max(3, Pixels(g.DpiX, 3));
            float side = Math.Max(1, d - 2 * (pad + thick / 2f));
            var box = new RectangleF((Width - side) / 2f, (Height - side) / 2f, side, side);
            using (var track = new Pen(Border, thick))
                g.DrawEllipse(track, box);
            float fraction = totalMs > 0 ? Math.Max(0f, Math.Min(1f, remainingMs / (float)totalMs)) : 0f;
            if (active && fraction > 0f)
            {
                using (var arc = new Pen(accentColor, thick) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(arc, box, -90f, 360f * fraction);
            }
            if (active)
            {
                using (var font = new Font("Segoe UI", Math.Max(16f, d * .19f), FontStyle.Bold))
                using (var small = new Font("Segoe UI", Math.Max(8f, d * .075f), FontStyle.Bold))
                using (var text = new SolidBrush(Fg))
                {
                    string caption = SecondsText(remainingMs);
                    SizeF size = g.MeasureString(caption, font);
                    SizeF unit = g.MeasureString("с", small);
                    float totalWidth = size.Width + unit.Width + 1f;
                    float x = (Width - totalWidth) / 2f;
                    float y = (Height - size.Height) / 2f;
                    g.DrawString(caption, font, text, x, y);
                    g.DrawString("с", small, text, x + size.Width + 1f, y + size.Height - unit.Height - d * .03f);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---- Крупная отметка результата: зелёная галочка / красный крестик ----
    internal sealed class ResultMark : Control
    {
        bool cross;

        public bool Cross
        {
            get { return cross; }
            set { if (cross != value) { cross = value; Invalidate(); } }
        }

        // Цвет семантики результата: успех — зелёный, ошибка/отклонение — красный.
        public Color MarkColor { get { return cross ? Danger : Success; } }

        public ResultMark()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.Graphic;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 12 || Height < 12) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color color = MarkColor;
            float d = Math.Min(Width, Height) - 8;
            var circle = new RectangleF((Width - d) / 2f, (Height - d) / 2f, d, d);
            using (var pen = new Pen(color, Math.Max(2.5f, d * .075f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                using (var glow = new SolidBrush(Color.FromArgb(40, color)))
                    g.FillEllipse(glow, circle);
                g.DrawEllipse(pen, circle);
                if (cross)
                {
                    float m = d * .28f;
                    g.DrawLine(pen, circle.Left + m, circle.Top + m, circle.Right - m, circle.Bottom - m);
                    g.DrawLine(pen, circle.Right - m, circle.Top + m, circle.Left + m, circle.Bottom - m);
                }
                else
                {
                    g.DrawLines(pen, new[]
                    {
                        new PointF(circle.Left + d * .26f, circle.Top + d * .52f),
                        new PointF(circle.Left + d * .44f, circle.Top + d * .70f),
                        new PointF(circle.Left + d * .76f, circle.Top + d * .32f)
                    });
                }
            }
        }
    }

    // ---- Полоса индикаторов измерений: 5 (газ-максимум) или 1 ----
    internal sealed class AttemptStrip : Control
    {
        Color accentColor = Gas;
        int total = 1, completed;
        int activeIndex = -1;
        bool rejected;

        public Color Accent
        {
            get { return accentColor; }
            set { if (accentColor != value) { accentColor = value; Invalidate(); } }
        }

        public AttemptStrip()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.Graphic;
            MinimumSize = new Size(0, 22);
        }

        public void Set(int total, int completed, int activeIndex, bool rejected)
        {
            total = Math.Max(1, total);
            completed = Math.Max(0, Math.Min(total, completed));
            if (this.total == total && this.completed == completed &&
                this.activeIndex == activeIndex && this.rejected == rejected) return;
            this.total = total;
            this.completed = completed;
            this.activeIndex = activeIndex;
            this.rejected = rejected;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 8 || Height < 8) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Индикаторы занимают всю ширину контрола без боковых отступов:
            // тогда блок «индикаторы + счётчик» центрируется как единое целое,
            // а не смещается вправо из-за внутренних полей.
            int total = Math.Max(1, this.total);
            int diameter = Math.Min(Height - 4, Math.Max(8, (Width - (total - 1) * 8) / total));
            if (diameter < 6) diameter = Math.Max(6, Height - 4);
            int spacing = total > 1 ? Math.Max(diameter, (Width - diameter) / (total - 1)) : 0;
            int startX = 0;
            int y = (Height - diameter) / 2;
            for (int i = 0; i < total; i++)
            {
                var dot = new Rectangle(startX + i * spacing, y, diameter, diameter);
                bool done = i < completed;
                bool activeDot = i == activeIndex && !done;
                if (done)
                {
                    using (var fill = new SolidBrush(Success)) g.FillEllipse(fill, dot);
                    using (var check = new Pen(Bg, Math.Max(1.5f, diameter * .14f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(check, new[]
                        {
                            new PointF(dot.Left + diameter * .26f, dot.Top + diameter * .52f),
                            new PointF(dot.Left + diameter * .44f, dot.Top + diameter * .70f),
                            new PointF(dot.Left + diameter * .74f, dot.Top + diameter * .30f)
                        });
                }
                else if (activeDot)
                {
                    using (var pen = new Pen(rejected ? Danger : accentColor, Math.Max(2f, diameter * .16f)))
                    {
                        g.DrawEllipse(pen, dot);
                        if (rejected)
                        {
                            float m = diameter * .34f;
                            g.DrawLine(pen, dot.Left + m, dot.Top + m, dot.Right - m, dot.Bottom - m);
                            g.DrawLine(pen, dot.Right - m, dot.Top + m, dot.Left + m, dot.Bottom - m);
                        }
                    }
                }
                else
                {
                    using (var pen = new Pen(Border, Math.Max(1.5f, diameter * .12f)))
                    using (var fill = new SolidBrush(HC ? Bg : Color.FromArgb(90, Border)))
                    {
                        g.FillEllipse(fill, dot);
                        g.DrawEllipse(pen, dot);
                    }
                }
            }
        }
    }

    // ============================================================
    //  База четырёх окон калибровки: общее оформление и переключение
    //  экранов Ready / Measuring / Preview. Автоматы состояний и
    //  транзакции остаются в наследниках.
    // ============================================================
    internal abstract class CalibrationDialogBase : Form
    {
        protected readonly MainForm owner;
        protected readonly bool isGas;
        protected readonly bool isMulti;
        protected readonly string channelChar;
        protected readonly Color accent;
        protected readonly int total;

        protected Label lblReadyCaption, lblReadyInstruction, lblReadyStage;
        protected Label lblPhase, lblStage, lblProgress, lblPercent;
        protected Label previewValue, lblPreviewTitle, lblPreviewInstruction;
        protected CalBar ProgressBar, previewBar;
        protected CountdownRing ring;
        protected ResultMark mark, previewMark;
        protected AttemptStrip strip;
        protected PedalArt art;
        protected Button btnStart, btnSave, btnRetry, btnCancel, closeBtn;
        protected Panel readyPanel, measurePanel, previewPanel;

        protected readonly Timer heartbeatTimer;
        internal bool SuppressCancel { get; set; }
        // Закрытие окна отправило CAL*_CANCEL: владелец должен дождаться
        // восстановления baseline, прежде чем открыться снова.
        internal bool CancelSentOnClose { get; set; }
        protected bool awaitingPreview;
        internal bool AwaitingPreview { get { return awaitingPreview; } }

        int acceptedStages;
        int holdTotalMs;
        int holdStageKey = -1;
        string previousPhase = "";
        protected string previewTitle = "Калибровка завершена!";

        // Живой процент нажатия приходит из телеметрии, процент этапов — из
        // CAL*_PROGRESS. Если телеметрия свежая, она единственный источник
        // полосы и процента: значение этапов не должно «прыгать» поверх него.
        bool livePercentSeen;
        int livePercentTick;
        const int LivePercentFreshMs = 400;

        const int WmSetRedraw = 0x000B;

        protected CalibrationDialogBase(MainForm owner, bool isGas, bool isMulti, ButtonGlyph glyph, string title)
        {
            this.owner = owner;
            this.isGas = isGas;
            this.isMulti = isMulti;
            channelChar = isGas ? "T" : "B";
            accent = isGas ? Gas : Brake;
            total = isMulti ? 5 : 1;

            Text = title;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 440);
            Font = owner.Font;
            ForeColor = Fg;
            BackColor = Bg;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.ResizeRedraw, true);

            var card = new GraphitePanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(18, 10, 18, 14) };
            var viewport = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = false, BackColor = Bg };
            var layout = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
            card.Controls.Add(layout);
            viewport.Controls.Add(card);
            Controls.Add(viewport);

            if (!HC)
            {
                SizeChanged += (s, e) => SetDialogRegion(this);
                HandleCreated += (s, e) => SetDialogRegion(this);
            }

            BuildHeader(layout, title, glyph);
            var body = new BufferedPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Color.Transparent };
            layout.Controls.Add(body, 0, 1);
            BuildReadyPanel(body);
            BuildMeasurePanel(body);
            BuildPreviewPanel(body);
            BuildButtons(layout);

            heartbeatTimer = new Timer { Interval = 1000 };
            heartbeatTimer.Tick += (s, e) =>
            {
                if (!owner.IsHandleCreated || owner.IsDisposed || !Visible)
                {
                    heartbeatTimer.Stop();
                    return;
                }
                owner.SendHeartbeat();
            };

            Load += OnCalibrationLoad;
            FormClosed += (s, e) =>
            {
                heartbeatTimer.Stop();
                heartbeatTimer.Dispose();
            };
        }

        void BuildHeader(TableLayoutPanel layout, string title, ButtonGlyph glyph)
        {
            var heading = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 4), BackColor = Color.Transparent };
            heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var markPanel = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            markPanel.Paint += (s, e) =>
            {
                int size = Pixels(e.Graphics.DpiX, 26);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                DrawButtonGlyph(e.Graphics, 0, (markPanel.Height - size) / 2, size, Fg, glyph);
            };
            heading.Controls.Add(markPanel, 0, 0);
            heading.Paint += (s, e) =>
            {
                using (var pen = new Pen(Border))
                    e.Graphics.DrawLine(pen, 0, heading.Height - 1, heading.Width, heading.Height - 1);
            };
            var titlePanel = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            var titleFont = new Font("Segoe UI", 14.5F, FontStyle.Bold);
            titlePanel.Paint += (s, e) => TextRenderer.DrawText(e.Graphics, title, titleFont, titlePanel.ClientRectangle, Fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            heading.Controls.Add(titlePanel, 1, 0);
            closeBtn = owner.MakeButton("×", false);
            closeBtn.Name = "closeBtn";
            closeBtn.Size = new Size(35, 33);
            closeBtn.Anchor = AnchorStyles.Right;
            closeBtn.AccessibleName = "Закрыть";
            closeBtn.DialogResult = DialogResult.Cancel;
            CancelButton = closeBtn;
            heading.Controls.Add(closeBtn, 2, 0);
            layout.Controls.Add(heading, 0, 0);
        }

        void BuildReadyPanel(Panel body)
        {
            readyPanel = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            var rp = (TableLayoutPanel)readyPanel;
            rp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var main = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            art = new PedalArt { Name = "PedalArt", Dock = DockStyle.Fill, Accent = accent, Margin = new Padding(0, 4, 16, 4) };
            main.Controls.Add(art, 0, 0);
            lblReadyInstruction = new Label
            {
                Name = "lblReadyInstruction", Dock = DockStyle.Fill, ForeColor = Fg, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 17F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 4, 2, 4), UseMnemonic = false
            };
            main.Controls.Add(lblReadyInstruction, 1, 0);
            rp.Controls.Add(main, 0, 0);

            // Сохранены для совместимости имён, но в новой композиции не показываются.
            lblReadyCaption = new Label { Name = "lblReadyCaption", Visible = false, Text = "" };
            lblReadyStage = new Label { Name = "lblReadyStage", Visible = false, Text = "" };
            body.Controls.Add(readyPanel);
        }

        void BuildMeasurePanel(Panel body)
        {
            measurePanel = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.Transparent, Margin = Padding.Empty };
            var mp = (TableLayoutPanel)measurePanel;
            mp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            mp.RowStyles.Add(new RowStyle(SizeType.Absolute, 164));
            mp.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            mp.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            mp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var center = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            center.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
            center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            center.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var gaugeHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 2, 14, 2) };
            ring = new CountdownRing { Name = "CountdownRing", Dock = DockStyle.Fill, Accent = accent };
            mark = new ResultMark { Name = "ResultMark", Dock = DockStyle.Fill, Visible = false };
            gaugeHost.Controls.Add(ring);
            gaugeHost.Controls.Add(mark);
            center.Controls.Add(gaugeHost, 0, 0);

            lblPhase = new Label
            {
                Name = "lblPhase", Dock = DockStyle.Fill, ForeColor = Fg, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 18F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(6, 2, 0, 2), UseMnemonic = false
            };
            center.Controls.Add(lblPhase, 1, 0);
            mp.Controls.Add(center, 0, 0);

            // Счётчик и индикаторы попыток — только у многократной калибровки
            // (газ-максимум). Три однократных окна счётчик и индикаторы не
            // показывают вовсе; внутренний подсчёт этапов при этом сохраняется.
            // Блок индикаторов идёт слева, числовой счётчик — справа от него,
            // весь блок центрируется как единое целое.
            var indicatorRow = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            indicatorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            indicatorRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            indicatorRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            indicatorRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var indicatorGroup = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight, BackColor = Color.Transparent, Margin = Padding.Empty
            };
            bool showAttempts = isMulti;
            strip = new AttemptStrip { Name = "AttemptStrip", Accent = accent, Size = new Size(170, 28), Margin = Padding.Empty, Visible = showAttempts };
            lblStage = new Label
            {
                Name = "lblStage", Text = "0/" + total, AutoSize = true, ForeColor = Fg, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 15F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(12, 0, 0, 0), Visible = showAttempts
            };
            indicatorGroup.Controls.Add(strip);
            indicatorGroup.Controls.Add(lblStage);
            indicatorRow.Controls.Add(indicatorGroup, 1, 0);
            mp.Controls.Add(indicatorRow, 0, 1);

            // Полоса нажатия и живой процент — на одной горизонтальной линии.
            var barRow = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            barRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            barRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            barRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var barHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 9, 12, 9) };
            // Имя ProgressBar сохранено: его значение читает регрессионный тест
            // и оно же служит видимой полосой нажатия.
            var measureBar = new CalBar { Name = "ProgressBar", Fill = accent, Dock = DockStyle.Fill };
            ProgressBar = measureBar;
            barHost.Controls.Add(measureBar);
            barRow.Controls.Add(barHost, 0, 0);
            lblPercent = new Label
            {
                Name = "lblPercent", Text = "0%", Dock = DockStyle.Fill, ForeColor = accent, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 21F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleRight,
                Margin = Padding.Empty
            };
            barRow.Controls.Add(lblPercent, 1, 0);
            mp.Controls.Add(barRow, 0, 2);

            lblProgress = new Label { Name = "lblProgress", Visible = false, Text = "", Dock = DockStyle.Fill };
            mp.Controls.Add(lblProgress, 0, 3);
            body.Controls.Add(measurePanel);
        }

        void BuildPreviewPanel(Panel body)
        {
            previewPanel = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.Transparent, Margin = Padding.Empty };
            var pp = (TableLayoutPanel)previewPanel;
            pp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pp.RowStyles.Add(new RowStyle(SizeType.Absolute, 132));
            pp.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            pp.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            pp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var main = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var markHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 2, 14, 2) };
            previewMark = new ResultMark { Name = "PreviewMark", Dock = DockStyle.Fill, Cross = false };
            markHost.Controls.Add(previewMark);
            main.Controls.Add(markHost, 0, 0);

            // Заголовок успешного завершения — по вертикальному центру галочки.
            // Строки под удалённый текст «Принято измерений…» больше нет.
            lblPreviewTitle = new Label
            {
                Name = "lblPreviewTitle", Dock = DockStyle.Fill, ForeColor = Success, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 18F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
            };
            main.Controls.Add(lblPreviewTitle, 1, 0);
            pp.Controls.Add(main, 0, 0);

            var barRow = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            barRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            barRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            barRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var barHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 10, 12, 10) };
            previewBar = new CalBar { Name = "previewBar", Fill = accent, Dock = DockStyle.Fill };
            barHost.Controls.Add(previewBar);
            barRow.Controls.Add(barHost, 0, 0);
            previewValue = new Label
            {
                Name = "previewValue", Text = "0%", Dock = DockStyle.Fill, ForeColor = accent, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 21F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleRight,
                Margin = Padding.Empty
            };
            barRow.Controls.Add(previewValue, 1, 0);
            pp.Controls.Add(barRow, 0, 1);

            lblPreviewInstruction = new Label
            {
                Name = "lblPreviewInstruction", Dock = DockStyle.Fill, ForeColor = Fg, BackColor = Color.Transparent,
                Font = new Font("Segoe UI", 13F, FontStyle.Regular), TextAlign = ContentAlignment.MiddleCenter,
                Margin = Padding.Empty, UseMnemonic = false
            };
            pp.Controls.Add(lblPreviewInstruction, 0, 2);
            body.Controls.Add(previewPanel);
        }

        void BuildButtons(TableLayoutPanel layout)
        {
            var buttons = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Color.Transparent };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            buttons.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

            btnSave = owner.MakeButton("Сохранить", true);
            btnSave.Name = "btnSave";
            ((RaceButton)btnSave).SelectionColor = accent;
            btnSave.Dock = DockStyle.Fill;
            btnSave.Margin = new Padding(0, 1, 0, 6);
            btnSave.Height = 40;
            btnSave.Visible = false;
            btnSave.Click += (s, e) => OnSaveClicked();
            buttons.Controls.Add(btnSave, 0, 0);

            var row = new BufferedTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var left = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = new Padding(0, 1, 6, 1) };
            btnStart = owner.MakeButton("Начать", true);
            btnStart.Name = "btnStart";
            ((RaceButton)btnStart).SelectionColor = accent;
            btnStart.Dock = DockStyle.Fill;
            btnStart.Margin = Padding.Empty;
            btnStart.Click += (s, e) => OnStartClicked();
            btnRetry = owner.MakeButton("Повторить", false);
            btnRetry.Name = "btnRetry";
            btnRetry.Dock = DockStyle.Fill;
            btnRetry.Margin = Padding.Empty;
            btnRetry.Visible = false;
            btnRetry.Click += (s, e) => OnRetryClicked();
            left.Controls.Add(btnStart);
            left.Controls.Add(btnRetry);
            row.Controls.Add(left, 0, 0);

            btnCancel = owner.MakeButton("Отмена", false);
            btnCancel.Name = "btnCancel";
            btnCancel.Dock = DockStyle.Fill;
            btnCancel.Margin = new Padding(6, 1, 0, 1);
            btnCancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(btnCancel, 1, 0);
            buttons.Controls.Add(row, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
        }

        void OnCalibrationLoad(object sender, EventArgs e)
        {
            ShowScreen(0, start: true, save: false, retry: false, cancel: true);
            OnReadyEntered();
            ActiveControl = btnStart;
            AcceptButton = btnStart;
            heartbeatTimer.Start();
        }

        protected void ShowPanel(int which)
        {
            readyPanel.Visible = which == 0;
            measurePanel.Visible = which == 1;
            previewPanel.Visible = which == 2;
        }

        protected void SetButtons(bool start, bool save, bool retry, bool cancel)
        {
            btnStart.Visible = start;
            btnSave.Visible = save;
            btnRetry.Visible = retry;
            btnCancel.Visible = cancel;
        }

        // Переключение экрана одним кадром: на время смены Visible блокируем
        // перерисовку формы и компоновку, затем показываем готовый результат.
        protected void ShowScreen(int which, bool start, bool save, bool retry, bool cancel)
        {
            bool freeze = IsHandleCreated;
            if (freeze) SendMessage(Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            SuspendLayout();
            try
            {
                ShowPanel(which);
                SetButtons(start, save, retry, cancel);
                PerformLayout();
            }
            finally
            {
                ResumeLayout(true);
                if (freeze)
                {
                    SendMessage(Handle, WmSetRedraw, (IntPtr)1, IntPtr.Zero);
                    Invalidate(true);
                    Update();
                }
            }
        }

        // Наследники задают собственные Stage и обрабатывают нажатия.
        protected abstract void OnStartClicked();
        protected abstract void OnRetryClicked();
        protected abstract void OnSaveClicked();
        protected virtual void OnReadyEntered() { }

        protected abstract bool PreviewLocked { get; }
        protected abstract bool IsMax { get; }

        protected void StartHeartbeat() { if (!heartbeatTimer.Enabled) heartbeatTimer.Start(); }

        // ---- Общий разбор прогресса (семантика полей прошивки сохраняется) ----
        internal void UpdateProgress(string phase, int stageNum, int totalSteps, int percent, bool stable, int range, int hold, string attempt)
        {
            UpdateProgress(phase, stageNum, totalSteps, percent, stable, range, hold, attempt, "");
        }

        internal void UpdateProgress(string phase, int stageNum, int totalSteps, int percent, bool stable, int range, int hold, string attempt, string rejectReason)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, int, int, int, bool, int, int, string>(UpdateProgress),
                    phase, stageNum, totalSteps, percent, stable, range, hold, attempt);
                return;
            }
            if (PreviewLocked) return;

            bool accepted = attempt == "accepted";
            bool rejected = attempt == "rejected";

            // stage — число уже принятых этапов. Принятая попытка ещё не
            // увеличена прошивкой до отпускания, поэтому учитываем её явно.
            int acceptedNow = Math.Min(total, Math.Max(0, stageNum) + (accepted ? 1 : 0));
            acceptedStages = acceptedNow;

            bool holdActive = phase == "HOLD" && hold > 0;
            if (holdActive)
            {
                if (previousPhase != "HOLD" || holdStageKey != stageNum)
                {
                    holdTotalMs = hold;   // полный ресурс удержания для текущей попытки
                    holdStageKey = stageNum;
                }
            }
            else
            {
                holdStageKey = -1;
            }
            previousPhase = phase;

            SetTextIfChanged(lblStage, acceptedStages + "/" + total);
            // Полоса и процент нажатия следуют реальным данным контроллера.
            // Процент этапов применяется только как резерв, пока свежей
            // телеметрии нет (иное значение давало скачок в момент accepted).
            if (!LivePercentFresh())
            {
                int shown = Math.Max(0, Math.Min(100, percent));
                SetTextIfChanged(lblPercent, shown + "%");
                if (ProgressBar != null) ProgressBar.Value = shown;
            }

            // Индикаторы: заполнено принятыми этапами, активный — текущий.
            int activeIndex = accepted ? -1 : Math.Min(total - 1, Math.Max(0, stageNum));
            strip.Set(total, acceptedStages, activeIndex, rejected);

            // Круговой таймер ↔ крупная отметка результата.
            bool showMark = accepted || rejected;
            if (showMark)
            {
                ring.Reset();
                mark.Cross = rejected;
                mark.Visible = true;
                ring.Visible = false;
            }
            else
            {
                mark.Visible = false;
                ring.Visible = true;
                if (holdActive) ring.StartHold(hold, holdTotalMs);
                else ring.Reset();
            }

            if (rejected)
            {
                SetColorIfChanged(lblPhase, Danger);
                // R4/M4: reason= из PROGRESS (early_release/unstable).
                string rejectedText = rejectReason == "unstable"
                    ? "Нажатие отклонено: усилие нестабильно. Удерживайте педаль неподвижно."
                    : rejectReason == "early_release"
                        ? "Нажатие отклонено: педаль отпущена раньше времени. Нажмите педаль снова."
                        : phase == "WAIT_PRESS"
                            ? "Нажатие отклонено. Нажмите педаль снова."
                            : "Нажатие отклонено. Отпустите педаль для повторной попытки.";
                SetTextIfChanged(lblPhase, rejectedText);
            }
            else if (accepted)
            {
                SetColorIfChanged(lblPhase, Success);
                SetTextIfChanged(lblPhase, "Нажатие принято. Отпустите педаль.");
            }
            else
            {
                SetColorIfChanged(lblPhase, Fg);
                SetTextIfChanged(lblPhase, MapPhase(phase));
            }
            SetTextIfChanged(lblProgress, "");
        }

        static string MapPhase(string phase)
        {
            switch (phase)
            {
                case "WAIT_IDLE": return "Измеряется опорное положение. Не касайтесь педали.";
                case "WAIT_PRESS": return "Нажмите педаль до упора.";
                case "HOLD": return "Удерживайте педаль.";
                case "WAIT_RELEASE": return "Отпустите педаль.";
                case "WAIT_RELEASE_BEFORE_RETRY": return "Отпустите педаль для повторной попытки.";
                default: return "Продолжайте измерение.";
            }
        }

        internal void UpdatePreview(int axisValue)
        {
            if (InvokeRequired) { BeginInvoke(new Action<int>(UpdatePreview), axisValue); return; }
            int pc = (int)Math.Round(axisValue * 100.0 / AxisMax);
            pc = Math.Max(0, Math.Min(100, pc));
            livePercentSeen = true;
            livePercentTick = Environment.TickCount;
            SetTextIfChanged(previewValue, pc + "%");
            SetTextIfChanged(lblPercent, pc + "%");
            if (ProgressBar != null) ProgressBar.Value = pc;
            if (previewBar != null) previewBar.Value = pc;
        }

        bool LivePercentFresh()
        {
            return livePercentSeen && unchecked(Environment.TickCount - livePercentTick) < LivePercentFreshMs;
        }

        static Control FindControlByName(Control parent, string name)
        {
            if (parent.Name == name) return parent;
            foreach (Control child in parent.Controls)
            {
                var found = FindControlByName(child, name);
                if (found != null) return found;
            }
            return null;
        }

        protected void EnterMeasuring()
        {
            awaitingPreview = false;
            ShowScreen(1, start: false, save: false, retry: false, cancel: true);
            AcceptButton = null;
            SetColorIfChanged(lblPhase, Fg);
            SetTextIfChanged(lblPhase, "Подготовка к измерению…");
            SetTextIfChanged(lblProgress, "");
            SetTextIfChanged(lblStage, "0/" + total);
        }

        protected void EnterCommitting()
        {
            awaitingPreview = true;
            ShowScreen(1, start: false, save: false, retry: false, cancel: true);
            AcceptButton = null;
            SetColorIfChanged(lblPhase, Fg);
            SetTextIfChanged(lblPhase, "Измерение завершено. Сохраняю результат…");
        }

        protected void EnterPreview()
        {
            awaitingPreview = false;
            ShowScreen(2, start: false, save: true, retry: true, cancel: true);
            AcceptButton = btnSave;
            SetTextIfChanged(lblPreviewTitle, previewTitle);
            SetColorIfChanged(lblPreviewTitle, Success);
            if (previewMark != null) previewMark.Cross = false;
            SetTextIfChanged(lblPreviewInstruction, "Проверьте педаль и нажмите «Сохранить».");
        }

        protected void EnterError()
        {
            awaitingPreview = false;
            ShowScreen(1, start: false, save: false, retry: true, cancel: true);
            AcceptButton = null;
            SetColorIfChanged(lblPhase, Danger);
            SetTextIfChanged(lblPhase, "Не удалось выполнить калибровку. Попробуйте ещё раз.");
        }

        protected void EnterSaved(bool saved)
        {
            AcceptButton = null;
            if (saved)
            {
                ShowScreen(2, start: false, save: false, retry: false, cancel: false);
                SetColorIfChanged(lblPhase, Success);
                SetTextIfChanged(lblPhase, "Сохранено");
                SetTextIfChanged(lblPreviewTitle, "Сохранено");
                SetColorIfChanged(lblPreviewTitle, Success);
                if (previewMark != null) previewMark.Cross = false;
            }
            else
            {
                ShowScreen(2, start: false, save: true, retry: true, cancel: true);
                SetColorIfChanged(lblPhase, Danger);
                SetTextIfChanged(lblPhase, "Сохранение не подтверждено");
                SetTextIfChanged(lblPreviewTitle, "Сохранение не подтверждено");
                SetColorIfChanged(lblPreviewTitle, Danger);
                if (previewMark != null) previewMark.Cross = true;
            }
        }

        // R4: доказанный отказ Save — GET полностью равен прежнему снимку.
        protected void EnterSavedRefusedProven()
        {
            ShowScreen(2, start: false, save: true, retry: true, cancel: true);
            SetColorIfChanged(lblPhase, Danger);
            SetTextIfChanged(lblPhase, "Сохранение отклонено: прежняя конфигурация Flash не изменилась");
            SetTextIfChanged(lblPreviewTitle, "Сохранение отклонено");
            SetColorIfChanged(lblPreviewTitle, Danger);
            if (previewMark != null) previewMark.Cross = true;
        }
    }
}
