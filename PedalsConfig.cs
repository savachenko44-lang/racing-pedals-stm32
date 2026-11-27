using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Drawing;
using System.Drawing.Drawing2D;

public class MainForm : Form
{
    SerialPort port;
    Thread reader;
    volatile bool running;
    readonly object portLock = new object();

    ComboBox portCombo;
    Button connectBtn, refreshBtn;
    Label statusLbl;
    Panel settingsPanel;
    CarbonTable settingsInner;

    // Brake (left)
    Label rawBLabel, axisBLabel;
    DarkProgressBar rawBBar, axisBBar;
    Button cal0B, calMaxB;
    RaceSlider dzBTrack;
    Label dzBValue;
    ComboBox curveBCombo;
    RaceButton[] curveBBtns;
    PictureBox curveBBox;

    // Gas (right)
    Label rawGLabel, axisGLabel;
    DarkProgressBar rawGBar, axisGBar;
    Button cal0G, calMaxG;
    RaceSlider dzGTrack;
    Label dzGValue;
    ComboBox curveGCombo;
    RaceButton[] curveGBtns;
    PictureBox curveGBox;

    Button resetBtn;

    string[] curves = { "Линейная", "Прогрессивная (x^2)", "Регрессивная (sqrt)", "S-кривая (smoothstep)", "Пользовательская (5 точек)" };

    int[] customB = { 0, 256, 512, 768, 1023 };
    int[] customG = { 0, 256, 512, 768, 1023 };
    int dragIndex = -1;
    bool dragIsGas = false;
    bool isLoading = false;

    // Пресеты кастомных кривых (хранятся в файле рядом с приложением)
    class CurvePreset
    {
        public string Name;
        public int[] P;
    }
    readonly List<CurvePreset> presets = new List<CurvePreset>();
    ComboBox presetBCombo, presetGCombo;
    bool presetsLoading = false;
    string presetFilePath;
    string selectedBName = "", selectedTName = "";
    volatile int rawBVal, rawTVal, axisBVal, axisTVal;
    volatile int zeroB, spanB, zeroT, spanT;
    int lastRawBarB, lastAxisB, lastRawBarT, lastAxisT;
    System.Windows.Forms.Timer autoApplyTimer;
    System.Windows.Forms.Timer uiTimer;
    System.Windows.Forms.Timer autoConnectTimer;
    // SettingsHeight removed (popup now auto-sizes)
    bool autoConnectEnabled = true;

    static readonly bool HC = SystemInformation.HighContrast;

    static readonly Color Bg = HC ? SystemColors.Window : Color.FromArgb(14, 14, 14);
    static readonly Color PanelBg = HC ? SystemColors.Control : Color.FromArgb(20, 20, 20);
    static readonly Color Fg = HC ? SystemColors.WindowText : Color.FromArgb(255, 255, 255);
    static readonly Color Muted = HC ? SystemColors.ControlText : Color.FromArgb(170, 170, 170);
    static readonly Color Accent = HC ? SystemColors.Highlight : Color.FromArgb(230, 63, 57);
    static readonly Color OnAccent = HC ? SystemColors.HighlightText : Color.White;
    static readonly Color Brake = HC ? SystemColors.Highlight : Color.FromArgb(230, 63, 57);
    static readonly Color Gas = HC ? SystemColors.Highlight : Color.FromArgb(180, 230, 60);
    static readonly Color Success = HC ? SystemColors.Highlight : Color.FromArgb(180, 230, 60);
    static readonly Color Danger = HC ? SystemColors.Highlight : Color.FromArgb(230, 63, 57);
    static readonly Color Border = HC ? SystemColors.ControlDark : Color.FromArgb(39, 39, 39);
    static readonly Color ButtonBg = HC ? SystemColors.ButtonFace : Color.FromArgb(39, 39, 39);
    static readonly Color ButtonHover = HC ? SystemColors.ButtonHighlight : Color.FromArgb(55, 55, 55);
    static readonly Color AccentHover = HC ? SystemColors.Highlight : Color.FromArgb(244, 75, 68);
    static readonly Color GraphBg = HC ? SystemColors.Window : Color.FromArgb(18, 23, 36);
    static readonly Color GraphGrid = HC ? SystemColors.ControlDark : Color.FromArgb(42, 51, 70);
    static readonly string[] curveShort = { "LIN", "x²", "SQRT", "S", "USER" };

    static float CurveShape(float x, int type)
    {
        switch (type)
        {
            case 1: return x * x;
            case 2: return (float)Math.Sqrt(x);
            case 3: return x * x * (3f - 2f * x);
            case 4:
                if (x <= 0.25f) return x;
                if (x <= 0.5f) return 0.25f + (x - 0.25f) * 0.8f;
                if (x <= 0.75f) return 0.45f + (x - 0.5f) * 2.2f;
                return 1f;
            default: return x;
        }
    }

    static void DrawMiniCurve(Graphics g, Rectangle r, int type, Color color)
    {
        float bx = r.Left + 8;
        float by = r.Top + 5;
        float bw = Math.Max(1f, r.Width - 16f);
        float bh = Math.Max(1f, r.Height - 10f);
        // dashed guide line removed per request
        using (var pen = new Pen(color, 2f))
        {
            PointF prev = new PointF(bx, by + bh);
            for (int i = 1; i <= 24; i++)
            {
                float x = i / 24f;
                var p = new PointF(bx + x * bw, by + bh - CurveShape(x, type) * bh);
                g.DrawLine(pen, prev, p);
                prev = p;
            }
        }
        if (type == 4)
        {
            using (var br = new SolidBrush(color))
                for (int i = 0; i < 5; i++)
                {
                    float x = i / 4f;
                    g.FillEllipse(br, bx + x * bw - 2f, by + bh - CurveShape(x, 4) * bh - 2f, 4f, 4f);
                }
        }
    }

    static Bitmap carbonTexture;

    static Bitmap CarbonTexture
    {
        get
        {
            if (carbonTexture == null)
            {
                carbonTexture = new Bitmap(12, 12);
                using (var g = Graphics.FromImage(carbonTexture))
                {
                    g.Clear(Color.FromArgb(18, 18, 18));
                    for (int y = 0; y < 12; y += 6)
                    {
                        for (int x = 0; x < 12; x += 6)
                        {
                            bool light = ((x / 6 + y / 6) % 2) == 0;
                            using (var br = new SolidBrush(Color.FromArgb(light ? 28 : 12, light ? 28 : 12, light ? 28 : 12)))
                                g.FillRectangle(br, x, y, 6, 6);
                            using (var pen = new Pen(Color.FromArgb(12, 255, 255, 255)))
                                g.DrawLine(pen, x, y + 5, x + 5, y);
                        }
                    }
                }
            }
            return carbonTexture;
        }
    }

    static void PaintCarbon(Graphics g, Rectangle r, Color accent, bool stripe)
    {
        if (HC || r.Width < 2 || r.Height < 2) return;
        using (var brush = new TextureBrush(CarbonTexture))
            g.FillRectangle(brush, r);
        using (var shade = new LinearGradientBrush(r, Color.FromArgb(100, 0, 0, 0), Color.FromArgb(25, 0, 0, 0), LinearGradientMode.Vertical))
            g.FillRectangle(shade, r);
        using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255)))
            g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        if (stripe)
        {
            using (var b = new SolidBrush(Color.FromArgb(225, accent)))
                g.FillRectangle(b, r.X, r.Y, 4, r.Height);
            using (var b = new SolidBrush(Color.FromArgb(90, accent)))
                g.FillRectangle(b, r.X + 5, r.Y, 2, r.Height);
        }
    }

    class CarbonPanel : Panel
    {
        public Color AccentColor { get; set; }
        public bool RacingStripe { get; set; }

        public CarbonPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            PaintCarbon(e.Graphics, ClientRectangle, AccentColor.IsEmpty ? Accent : AccentColor, RacingStripe);
        }
    }

    class CarbonTable : TableLayoutPanel
    {
        public Color AccentColor { get; set; }
        public bool RacingStripe { get; set; }

        public CarbonTable()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            PaintCarbon(e.Graphics, ClientRectangle, AccentColor.IsEmpty ? Accent : AccentColor, RacingStripe);
        }
    }

    static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        if (r.Width < d || r.Height < d)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    class RaceButton : Button
    {
        bool hover;
        bool focus;
        public bool Primary { get; set; }
        public bool Selected { get; set; }
        int curveIndex = -1;
        public int CurveIndex { get { return curveIndex; } set { curveIndex = value; } }

        public RaceButton(bool primary)
        {
            Primary = primary;
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
            MouseEnter += (s, e) => { hover = true; Invalidate(); };
            MouseLeave += (s, e) => { hover = false; Invalidate(); };
            Enter += (s, e) => { focus = true; Invalidate(); };
            Leave += (s, e) => { focus = false; Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var r = ClientRectangle;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool active = Primary || Selected;
            Color fill = !Enabled ? Border : active ? (hover ? AccentHover : Accent) : (hover ? ButtonHover : ButtonBg);
            var btnRect = new Rectangle(r.X, r.Y, r.Width, r.Height);
            using (var path = RoundedRect(btnRect, 4))
            {
                using (var br = new SolidBrush(fill)) g.FillPath(br, path);
                if (CurveIndex < 0)
                    using (var pen = new Pen(focus ? Fg : Color.FromArgb(120, 0, 0, 0), focus ? 2 : 1))
                        g.DrawRectangle(pen, btnRect);
            }
            // no accent border around curve buttons
            if (CurveIndex >= 0)
            {
                DrawMiniCurve(g, r, CurveIndex, active ? OnAccent : Fg);
                return;
            }
            TextRenderer.DrawText(g, Text, Font, r, active ? OnAccent : Fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    class RaceSlider : Control
    {
        int min, max, val;
        bool dragging;

        public event EventHandler ValueChanged;

        public int Minimum
        {
            get { return min; }
            set { min = value; if (val < min) val = min; Invalidate(); }
        }

        public int Maximum
        {
            get { return max; }
            set { max = value; if (val > max) val = max; Invalidate(); }
        }

        public int Value
        {
            get { return val; }
            set
            {
                int v = Math.Max(min, Math.Min(max, value));
                if (v == val) return;
                val = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        public RaceSlider()
        {
            min = 0;
            max = 100;
            val = 0;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            ForeColor = Fg;
            AccessibleRole = AccessibleRole.Slider;
            Cursor = Cursors.Hand;
            MouseEnter += (s, e) => { if (!Focused) Focus(); };
        }

        Rectangle TrackRect()
        {
            var r = ClientRectangle;
            return new Rectangle(10, r.Top + (r.Height - 6) / 2, Math.Max(1, r.Width - 20), 6);
        }

        void SetFromX(int x)
        {
            var t = TrackRect();
            double p = (double)(x - t.X) / t.Width;
            if (p < 0) p = 0;
            else if (p > 1) p = 1;
            Value = (int)Math.Round(min + p * (max - min));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                Capture = true;
                SetFromX(e.X);
                Focus();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) SetFromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging) { dragging = false; Capture = false; }
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int step = Math.Max(1, (max - min) / 10);
            switch (e.KeyCode)
            {
                case Keys.Left:
                case Keys.Down: Value -= step; break;
                case Keys.Right:
                case Keys.Up: Value += step; break;
                case Keys.PageDown: Value -= step * 3; break;
                case Keys.PageUp: Value += step * 3; break;
                case Keys.Home: Value = min; break;
                case Keys.End: Value = max; break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            Value += e.Delta > 0 ? 1 : -1;
            base.OnMouseWheel(e);
        }

        const int WM_MOUSEWHEEL = 0x020A;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL && ClientRectangle.Contains(PointToClient(Control.MousePosition)))
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                Value += delta > 0 ? 1 : -1;
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var t = TrackRect();

            using (var path = RoundedRect(t, 3))
            using (var br = new SolidBrush(Border))
                g.FillPath(br, path);

            double range = max - min;
            double p = range > 0 ? (double)(val - min) / range : 0;
            if (p < 0) p = 0;
            else if (p > 1) p = 1;
            int px = t.X + (int)Math.Round(p * t.Width);
            if (px > t.X)
            {
                var filled = new Rectangle(t.X, t.Y, px - t.X, t.Height);
                using (var path = RoundedRect(filled, 3))
                using (var br = new SolidBrush(Accent))
                    g.FillPath(br, path);
            }

            int thumbSize = 12;
            var thumbRect = new Rectangle(px - thumbSize / 2, t.Y + t.Height / 2 - thumbSize / 2, thumbSize, thumbSize);
            using (var br = new SolidBrush(ButtonHover)) g.FillEllipse(br, thumbRect);
            using (var pen = new Pen(Focused ? Accent : Muted, Focused ? 2 : 1)) g.DrawEllipse(pen, thumbRect);
        }
    }

    class GraphBox : PictureBox
    {
        public GraphBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
    }

    class DarkProgressBar : ProgressBar
    {
        readonly Color fill;

        public DarkProgressBar(Color fill)
        {
            this.fill = fill;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void SetValue(int value)
        {
            int v = Math.Max(Minimum, Math.Min(Maximum, value));
            if (Value == v) return;
            Value = v;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var r = ClientRectangle;
            var g = e.Graphics;
            using (var bg = new SolidBrush(GraphBg)) g.FillRectangle(bg, r);
            if (Maximum > Minimum && Value > Minimum)
            {
                int w = (int)Math.Round((double)(Value - Minimum) / (Maximum - Minimum) * r.Width);
                using (var br = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(2, w), r.Height), Border, fill, LinearGradientMode.Vertical))
                    g.FillRectangle(br, 0, 0, w, r.Height);
                using (var pen = new Pen(Color.FromArgb(55, 0, 0, 0)))
                    for (int x = 0; x < w; x += 9)
                        g.DrawLine(pen, x, 0, x, r.Height);
                using (var pen = new Pen(fill)) g.DrawLine(pen, 0, 0, w, 0);
            }
            using (var pen = new Pen(Border)) g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }
    }

    public MainForm()
    {
        Text = "Racing Pedals · CARBON v1.0";
        try
        {
            var appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (appIcon != null) Icon = appIcon;
        }
        catch { }
        Width = 980;
        Height = 780;
        MinimumSize = new Size(900, 720);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10F);
        BackColor = Bg;
        ForeColor = Fg;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

        autoApplyTimer = new System.Windows.Forms.Timer { Interval = 400 };
        autoApplyTimer.Tick += (s, e) => { autoApplyTimer.Stop(); Apply(); };

        autoConnectTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        autoConnectTimer.Tick += (s, e) => TryAutoConnect();

        uiTimer = new System.Windows.Forms.Timer { Interval = 16 };
        uiTimer.Tick += (s, e) => UpdateTelemetryUI();

        var root = new CarbonTable
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10),
            BackColor = Bg
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        Controls.Add(root);

        // ---- top: status + скрытое меню настроек ----
        var top = new CarbonTable { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true, BackColor = Color.Transparent };
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var brandLbl = new Label
        {
            Text = "RACING PEDALS // CARBON",
            AutoSize = true,
            ForeColor = Accent,
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            BackColor = Color.Transparent,
            Margin = new Padding(0, 6, 16, 0)
        };
        top.Controls.Add(brandLbl, 0, 0);

        statusLbl = MakeLabel("Отключено");
        statusLbl.ForeColor = Danger;
        statusLbl.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        statusLbl.Margin = new Padding(0, 6, 8, 0);
        top.Controls.Add(statusLbl, 1, 0);

        var settingsBtn = MakeButton("Настройки");
        settingsBtn.Width = 110;
        settingsBtn.Height = 28;
        settingsBtn.Anchor = AnchorStyles.Right;
        top.Controls.Add(settingsBtn, 2, 0);

        // Settings as popup (does not affect layout)
        settingsPanel = new Panel
        {
            Size = new Size(620, 44),
            Visible = false,
            BackColor = Color.FromArgb(230, 24, 31, 46),
            Padding = new Padding(4),
            BorderStyle = BorderStyle.FixedSingle
        };
        settingsInner = new CarbonTable
        {
            ColumnCount = 5,
            Dock = DockStyle.Fill,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        settingsInner.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        settingsInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settingsInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settingsInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settingsInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        settingsInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        
        settingsInner.Controls.Add(MakeLabel("COM-порт:"), 0, 0);
        portCombo = new ComboBox { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = ButtonBg, ForeColor = Fg, FlatStyle = FlatStyle.Flat, Anchor = AnchorStyles.Left };
        MakeFocusable(portCombo, "COM-порт");
        settingsInner.Controls.Add(portCombo, 1, 0);
        refreshBtn = MakeButton("Обновить");
        refreshBtn.Click += (s, e) => { RefreshPorts(); if (autoConnectEnabled) TryAutoConnect(); };
        settingsInner.Controls.Add(refreshBtn, 2, 0);
        connectBtn = MakeButton("Подключить", true);
        connectBtn.Margin = new Padding(2, 2, 0, 2);
        connectBtn.Click += (s, e) => { autoConnectEnabled = false; autoConnectTimer.Stop(); ToggleConnect(); };
        settingsInner.Controls.Add(connectBtn, 3, 0);
        
        // Format Flash on right side, second row
        var formatBtn = MakeButton("Формат Flash");
        formatBtn.Margin = new Padding(60, 2, 0, 2);
        formatBtn.Click += (s, e) => { if (MessageBox.Show("Полностью очистить Flash и сбросить настройки?", "Формат", MessageBoxButtons.YesNo) == DialogResult.Yes) { Send("FORMAT"); Get(); } };
        settingsInner.Controls.Add(formatBtn, 4, 0);
        settingsPanel.Controls.Add(settingsInner);
        // Position popup below settings button
        settingsBtn.Click += (s, e) =>
        {
            settingsPanel.Visible = !settingsPanel.Visible;
            ((Button)s).Text = settingsPanel.Visible ? "Скрыть" : "Настройки";
            if (settingsPanel.Visible)
            {
                int x = ClientSize.Width - settingsPanel.Width - 10;
                int y = top.Bottom + 2;
                settingsPanel.Location = new Point(x, y);
                settingsPanel.BringToFront();
            }
        };
        root.Controls.Add(top, 0, 0);

        // ---- pedals row: brake left, gas right ----
        LoadPresets();
        var pedals = new CarbonTable { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = new Padding(0, 8, 0, 0) };
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        pedals.Controls.Add(MakePedalPanel("Brake", false), 0, 0);
        pedals.Controls.Add(MakePedalPanel("Throttle", true), 1, 0);
        root.Controls.Add(pedals, 0, 1);
        RestorePresetSelection();

        // ---- bottom: actions (full width) + narrow log ----
        var bottom = new CarbonTable { Dock = DockStyle.Bottom, Height = 62, ColumnCount = 1, RowCount = 1, BackColor = Color.Transparent };
        bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var actions = MakeGroup("Действия");
        var af = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 1, AutoSize = true, BackColor = Color.Transparent, Padding = new Padding(0, 0, 0, 0) };
        af.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        af.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        resetBtn = MakeButton("Сбросить");
        resetBtn.Dock = DockStyle.Fill;
        resetBtn.Margin = new Padding(2, 0, 2, 0);
        resetBtn.Click += (s, e) => { if (MessageBox.Show("Сбросить настройки?", "Сброс", MessageBoxButtons.YesNo) == DialogResult.Yes) { Send("RESET"); Get(); } };
        af.Controls.Add(resetBtn, 0, 0);
        
        actions.Controls.Add(af);
        bottom.Controls.Add(actions, 0, 0);
        Controls.Add(bottom);
        
        // Add settings popup on top of everything
        Controls.Add(settingsPanel);
        settingsPanel.BringToFront();
        
        RefreshPorts();
        Shown += (s, e) =>
        {
            uiTimer.Start();
            autoConnectTimer.Start();
            if (!TryAutoConnect())
            {
                statusLbl.Text = "Ожидание педалей…";
                statusLbl.ForeColor = Muted;
            }
        };
    }

    Panel MakePedalPanel(string title, bool isGas)
    {
        var p = new CarbonPanel
        {
            Dock = DockStyle.Fill,
            BackColor = PanelBg,
            Padding = new Padding(10, 4, 6, 4),
            Margin = new Padding(4),
            AccentColor = isGas ? Gas : Brake,
            RacingStripe = true
        };

        var t = new CarbonTable { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.Transparent, Padding = new Padding(0), Margin = new Padding(0) };
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // title
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // raw scale
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // axis scale
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // vals
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // cal buttons
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // dz label
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // dz track
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // curve selector
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100F)); // graph

        var titleLbl = new Label
        {
            Text = title,
            AutoSize = false,
            Height = 28,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 14F, FontStyle.Bold),
            ForeColor = isGas ? Gas : Brake,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        t.Controls.Add(titleLbl, 0, 0);

        var rawRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 1) };
        rawRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        rawRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var rawCap = new Label { Text = "RAW", AutoSize = true, ForeColor = Muted, Font = new Font("Consolas", 9F, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 3, 8, 0) };
        rawRow.Controls.Add(rawCap, 0, 0);
        var rawBar = new DarkProgressBar(Muted) { Minimum = 0, Maximum = 1023, Value = 0, Height = 10, Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous };
        if (isGas) rawGBar = rawBar; else rawBBar = rawBar;
        rawRow.Controls.Add(rawBar, 1, 0);
        t.Controls.Add(rawRow, 0, 1);

        var axisRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 1, 0, 2) };
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var axisCap = new Label { Text = "AXS", AutoSize = true, ForeColor = isGas ? Gas : Brake, Font = new Font("Consolas", 9F, FontStyle.Bold), BackColor = Color.Transparent, Margin = new Padding(0, 5, 8, 0) };
        axisRow.Controls.Add(axisCap, 0, 0);
        var axisBar = new DarkProgressBar(isGas ? Gas : Brake) { Minimum = 0, Maximum = 1023, Value = 0, Height = 22, Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous };
        if (isGas) axisGBar = axisBar; else axisBBar = axisBar;
        axisRow.Controls.Add(axisBar, 1, 0);
        t.Controls.Add(axisRow, 0, 2);

        var vals = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 2) };
        if (isGas)
        {
            rawGLabel = new Label { Text = "raw: -", AutoSize = true, ForeColor = Fg, Font = new Font("Consolas", 10F, FontStyle.Bold), Margin = new Padding(0, 0, 14, 0) };
            axisGLabel = new Label { Text = "axis: 0", AutoSize = true, ForeColor = Gas, Font = new Font("Consolas", 11F, FontStyle.Bold) };
            vals.Controls.Add(rawGLabel); vals.Controls.Add(axisGLabel);
        }
        else
        {
            rawBLabel = new Label { Text = "raw: -", AutoSize = true, ForeColor = Fg, Font = new Font("Consolas", 10F, FontStyle.Bold), Margin = new Padding(0, 0, 14, 0) };
            axisBLabel = new Label { Text = "axis: 0", AutoSize = true, ForeColor = Brake, Font = new Font("Consolas", 11F, FontStyle.Bold) };
            vals.Controls.Add(rawBLabel); vals.Controls.Add(axisBLabel);
        }
        t.Controls.Add(vals, 0, 3);

        var calRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 2) };
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        Button b0, b1;
        if (isGas)
        {
            cal0G = MakeButton("Ноль");
            cal0G.Dock = DockStyle.Fill;
            cal0G.Margin = new Padding(10, 2, 2, 2);
            cal0G.Click += (s, e) => Send("CAL0 T");
            calMaxG = MakeButton("Максимум");
            calMaxG.Dock = DockStyle.Fill;
            calMaxG.Margin = new Padding(2, 2, 10, 2);
            calMaxG.Click += (s, e) => Send("CALMAX T");
            b0 = cal0G; b1 = calMaxG;
        }
        else
        {
            cal0B = MakeButton("Ноль");
            cal0B.Dock = DockStyle.Fill;
            cal0B.Margin = new Padding(10, 2, 2, 2);
            cal0B.Click += (s, e) => Send("CAL0 B");
            calMaxB = MakeButton("Максимум");
            calMaxB.Dock = DockStyle.Fill;
            calMaxB.Margin = new Padding(2, 2, 10, 2);
            calMaxB.Click += (s, e) => Send("CALMAX B");
            b0 = cal0B; b1 = calMaxB;
        }
        calRow.Controls.Add(b0, 0, 0);
        calRow.Controls.Add(b1, 1, 0);
        t.Controls.Add(calRow, 0, 4);

        var dzLabel = new Label { Text = "Мёртвая зона (%):", AutoSize = true, ForeColor = Fg, Margin = new Padding(0, 1, 0, 1), BackColor = Color.Transparent };
        t.Controls.Add(dzLabel, 0, 5);

        var dzRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 1, 0, 4) };
        dzRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        dzRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dzRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (isGas)
        {
            dzGTrack = new RaceSlider { Minimum = 0, Maximum = 30, Dock = DockStyle.Fill, AccessibleName = title + " — мёртвая зона" };
            dzGTrack.ValueChanged += (s, e) => { dzGValue.Text = dzGTrack.Value.ToString(); InvalidateGraphs(); if (!isLoading && autoApplyTimer != null) { autoApplyTimer.Stop(); autoApplyTimer.Start(); } };
            dzGValue = new Label { Text = "0", AutoSize = true, ForeColor = Gas, Font = new Font("Consolas", 11F, FontStyle.Bold), Margin = new Padding(6, 6, 0, 0), Anchor = AnchorStyles.Left };
            dzRow.Controls.Add(dzGTrack, 0, 0);
            dzRow.Controls.Add(dzGValue, 1, 0);
        }
        else
        {
            dzBTrack = new RaceSlider { Minimum = 0, Maximum = 30, Dock = DockStyle.Fill, AccessibleName = title + " — мёртвая зона" };
            dzBTrack.ValueChanged += (s, e) => { dzBValue.Text = dzBTrack.Value.ToString(); InvalidateGraphs(); if (!isLoading && autoApplyTimer != null) { autoApplyTimer.Stop(); autoApplyTimer.Start(); } };
            dzBValue = new Label { Text = "0", AutoSize = true, ForeColor = Brake, Font = new Font("Consolas", 11F, FontStyle.Bold), Margin = new Padding(6, 6, 0, 0), Anchor = AnchorStyles.Left };
            dzRow.Controls.Add(dzBTrack, 0, 0);
            dzRow.Controls.Add(dzBValue, 1, 0);
        }
        t.Controls.Add(dzRow, 0, 6);

        ComboBox curveCombo;
        if (isGas)
        {
            curveGCombo = new ComboBox { Visible = false };
            curveCombo = curveGCombo;
        }
        else
        {
            curveBCombo = new ComboBox { Visible = false };
            curveCombo = curveBCombo;
        }
        curveCombo.Items.AddRange(curves);
        curveCombo.SelectedIndex = 0;

        var curveBtns = new RaceButton[curveShort.Length];
        var selector = new TableLayoutPanel
        {
            ColumnCount = 5,
            Dock = DockStyle.Fill,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 10, 0, 0)
        };
        for (int i = 0; i < 5; i++) selector.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20F));
        selector.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
        for (int i = 0; i < curveShort.Length; i++)
        {
            var b = new RaceButton(false)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(i == 0 ? 10 : 2, 0, i == curveShort.Length - 1 ? 10 : 2, 0),
                AccessibleName = title + " — " + curves[i],
                Selected = i == 0,
                CurveIndex = i
            };
            int idx = i;
            b.Click += (s, e) => { curveCombo.SelectedIndex = idx; };
            curveBtns[i] = b;
            selector.Controls.Add(b, i, 0);
        }
        if (isGas) curveGBtns = curveBtns; else curveBBtns = curveBtns;

        curveCombo.SelectedIndexChanged += (s, e) =>
        {
            var btns = isGas ? curveGBtns : curveBBtns;
            if (btns != null)
                for (int i = 0; i < btns.Length; i++) btns[i].Selected = (i == curveCombo.SelectedIndex);
            InvalidateGraphs();
            if (!isLoading && autoApplyTimer != null) { autoApplyTimer.Stop(); autoApplyTimer.Start(); }
        };
        t.Controls.Add(selector, 0, 7);

        GraphBox box = new GraphBox { Dock = DockStyle.Fill, BackColor = GraphBg, BorderStyle = BorderStyle.FixedSingle, MinimumSize = new Size(100, 120), Cursor = Cursors.Hand };
        box.Resize += (s, e) => box.Invalidate();
        if (isGas)
        {
            curveGBox = box;
            box.Paint += (s, e) => DrawCurve(e.Graphics, dzGTrack.Value, curveGCombo.SelectedIndex, Gas, true);
            box.MouseDown += (s, e) => OnCurveMouseDown(e, true);
            box.MouseMove += (s, e) => OnCurveMouseMove(e, true);
            box.MouseUp += (s, e) => OnCurveMouseUp(e, true);
        }
        else
        {
            curveBBox = box;
            box.Paint += (s, e) => DrawCurve(e.Graphics, dzBTrack.Value, curveBCombo.SelectedIndex, Brake, false);
            box.MouseDown += (s, e) => OnCurveMouseDown(e, false);
            box.MouseMove += (s, e) => OnCurveMouseMove(e, false);
            box.MouseUp += (s, e) => OnCurveMouseUp(e, false);
        }
        t.Controls.Add(box, 0, 8);

        // ---- preset row (under the graph): choose / save / delete custom curves ----
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var presetRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            AutoSize = true,
            BackColor = Color.Transparent,
            Margin = new Padding(10, 6, 10, 2)
        };
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));

        var presetCombo = new ComboBox
        {
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ButtonBg,
            ForeColor = Fg,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9F),
            Margin = new Padding(0, 1, 4, 1),
            AccessibleName = title + " — пресеты кривых"
        };
        MakeFocusable(presetCombo, title + " — пресеты кривых");

        var savePresetBtn = MakeButton("Сохранить", false);
        savePresetBtn.AutoSize = false;
        savePresetBtn.Width = 104;
        savePresetBtn.Height = 28;
        savePresetBtn.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        savePresetBtn.Margin = new Padding(0, 1, 4, 1);
        savePresetBtn.AccessibleName = title + " — сохранить пресет";
        savePresetBtn.Click += (s, e) => SaveCurrentAsPreset(isGas);

        var delPresetBtn = MakeButton("✕", false);
        delPresetBtn.AutoSize = false;
        delPresetBtn.Width = 30;
        delPresetBtn.Height = 28;
        delPresetBtn.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        delPresetBtn.Margin = new Padding(0, 1, 0, 1);
        delPresetBtn.AccessibleName = title + " — удалить пресет";
        delPresetBtn.Click += (s, e) => DeleteSelectedPreset(presetCombo, isGas);

        presetRow.Controls.Add(presetCombo, 0, 0);
        presetRow.Controls.Add(savePresetBtn, 1, 0);
        presetRow.Controls.Add(delPresetBtn, 2, 0);
        t.Controls.Add(presetRow, 0, 9);

        if (isGas) presetGCombo = presetCombo; else presetBCombo = presetCombo;
        presetCombo.SelectedIndexChanged += (s, e) =>
        {
            if (presetsLoading) return;
            int pi = presetCombo.SelectedIndex - 1;
            if (pi >= 0 && pi < presets.Count) ApplyPreset(presetCombo, isGas);
        };
        FillPresetCombo(presetCombo, isGas);

        p.Controls.Add(t);
        return p;
    }

    // ================= пресеты кастомных кривых =================

    string PresetFile()
    {
        if (presetFilePath != null) return presetFilePath;
        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        string candidate = Path.Combine(dir, "curves.txt");
        try
        {
            // проверяем, что каталог приложения доступен на запись
            using (var fs = new FileStream(candidate, FileMode.Append, FileAccess.Write)) { }
            presetFilePath = candidate;
        }
        catch
        {
            string ad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RacingPedals");
            Directory.CreateDirectory(ad);
            presetFilePath = Path.Combine(ad, "curves.txt");
        }
        return presetFilePath;
    }

    void LoadPresets()
    {
        presets.Clear();
        selectedBName = "";
        selectedTName = "";
        try
        {
            string path = PresetFile();
            if (!File.Exists(path)) return;
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("# selectedB=")) { selectedBName = line.Substring(12).Trim(); continue; }
                if (line.StartsWith("# selectedT=")) { selectedTName = line.Substring(12).Trim(); continue; }
                if (line.StartsWith("#")) continue;
                int bar = line.IndexOf('|');
                if (bar <= 0) continue;
                string name = line.Substring(0, bar).Trim();
                var parts = line.Substring(bar + 1).Split(',');
                if (name.Length == 0 || parts.Length != 5) continue;
                var pts = new int[5];
                bool okAll = true;
                for (int i = 0; i < 5; i++)
                {
                    int v;
                    if (!int.TryParse(parts[i].Trim(), out v)) { okAll = false; break; }
                    pts[i] = Math.Max(0, Math.Min(1023, v));
                }
                if (!okAll) continue;
                presets.Add(new CurvePreset { Name = name, P = pts });
            }
        }
        catch { }
    }

    void SavePresetsToDisk()
    {
        try
        {
            var lines = new List<string>();
            lines.Add("# Racing Pedals — пресеты кастомных кривых (5 точек, 0..1023)");
            lines.Add("# selectedB=" + selectedBName);
            lines.Add("# selectedT=" + selectedTName);
            foreach (var p in presets)
                lines.Add(p.Name + "|" + string.Join(",", Array.ConvertAll(p.P, x => x.ToString())));
            File.WriteAllLines(PresetFile(), lines.ToArray(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось сохранить пресеты:\n" + ex.Message, "Пресеты",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void FillPresetCombo(ComboBox combo, bool isGas)
    {
        if (combo == null) return;
        bool prev = presetsLoading;
        presetsLoading = true;
        combo.Items.Clear();
        combo.Items.Add("Новый пресет");
        foreach (var p in presets) combo.Items.Add(p.Name);

        string want = isGas ? selectedTName : selectedBName;
        int idx = 0;
        if (!string.IsNullOrEmpty(want))
        {
            int pi = presets.FindIndex(p => string.Equals(p.Name, want, StringComparison.OrdinalIgnoreCase));
            if (pi >= 0) idx = pi + 1;
        }
        if (idx >= combo.Items.Count) idx = 0;
        combo.SelectedIndex = idx;
        presetsLoading = prev;
    }

    void RefreshPresetCombos()
    {
        int bi = presetBCombo != null ? presetBCombo.SelectedIndex : 0;
        int gi = presetGCombo != null ? presetGCombo.SelectedIndex : 0;
        FillPresetCombo(presetBCombo, false);
        FillPresetCombo(presetGCombo, true);
        presetsLoading = true;
        if (presetBCombo != null && bi >= 0 && bi < presetBCombo.Items.Count) presetBCombo.SelectedIndex = bi;
        if (presetGCombo != null && gi >= 0 && gi < presetGCombo.Items.Count) presetGCombo.SelectedIndex = gi;
        presetsLoading = false;
    }

    // Восстановление выбранного пресета при запуске (без записи в педаль —
    // устройство уже хранит эти точки в своей flash-памяти)
    void RestorePresetSelection()
    {
        isLoading = true;
        ApplyPresetLocally(presetBCombo, false);
        ApplyPresetLocally(presetGCombo, true);
        isLoading = false;
        InvalidateGraphs();
    }

    void ApplyPresetLocally(ComboBox combo, bool isGas)
    {
        if (combo == null) return;
        int pi = combo.SelectedIndex - 1;
        if (pi < 0 || pi >= presets.Count) return;
        int[] src = presets[pi].P;
        int[] dst = isGas ? customG : customB;
        for (int i = 0; i < 5; i++) dst[i] = Math.Max(0, Math.Min(1023, src[i]));
        var curveCombo = isGas ? curveGCombo : curveBCombo;
        if (curveCombo != null) curveCombo.SelectedIndex = 4;
    }

    void ApplyPreset(ComboBox combo, bool isGas)
    {
        int pi = combo.SelectedIndex - 1;
        if (isGas) selectedTName = (pi >= 0 && pi < presets.Count) ? presets[pi].Name : "";
        else selectedBName = (pi >= 0 && pi < presets.Count) ? presets[pi].Name : "";
        SavePresetsToDisk();
        if (pi < 0 || pi >= presets.Count) return;

        int[] src = presets[pi].P;
        int[] dst = isGas ? customG : customB;
        for (int i = 0; i < 5; i++) dst[i] = Math.Max(0, Math.Min(1023, src[i]));

        var curveCombo = isGas ? curveGCombo : curveBCombo;
        if (curveCombo != null)
        {
            isLoading = true;
            curveCombo.SelectedIndex = 4; // «Пользовательская (5 точек)»
            isLoading = false;
        }
        InvalidateGraphs();
        Send("SETCUSTOM " + (isGas ? "T " : "B ") + string.Join(",", Array.ConvertAll(dst, x => x.ToString())));
        Apply();
    }

    void SaveCurrentAsPreset(bool isGas)
    {
        int[] src = isGas ? customG : customB;
        var combo = isGas ? presetGCombo : presetBCombo;
        int selected = combo != null ? combo.SelectedIndex - 1 : -1;
        int target;

        if (selected >= 0 && selected < presets.Count)
        {
            // выбран уже сохранённый пресет — тихо перезаписываем его текущими точками
            target = selected;
            presets[target].P = (int[])src.Clone();
        }
        else
        {
            string suggested = (isGas ? "Газ" : "Тормоз") + " " + DateTime.Now.ToString("dd.MM HH:mm");
            string name = PromptText("Новый пресет", "Название пресета:", suggested);
            if (name == null) return;
            name = name.Trim().Replace('|', '/');
            if (name.Length == 0) return;

            target = presets.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target >= 0) presets[target].P = (int[])src.Clone();
            else
            {
                presets.Add(new CurvePreset { Name = name, P = (int[])src.Clone() });
                target = presets.Count - 1;
            }
        }

        if (isGas) selectedTName = presets[target].Name;
        else selectedBName = presets[target].Name;

        SavePresetsToDisk();
        RefreshPresetCombos();
        if (combo != null)
        {
            presetsLoading = true;
            combo.SelectedIndex = target + 1;
            presetsLoading = false;
        }
    }

    void DeleteSelectedPreset(ComboBox combo, bool isGas)
    {
        int pi = combo.SelectedIndex - 1;
        if (pi < 0 || pi >= presets.Count)
        {
            MessageBox.Show("Сначала выберите пресет из списка.", "Пресеты",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show("Удалить пресет «" + presets[pi].Name + "»?", "Пресеты",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        string deleted = presets[pi].Name;
        presets.RemoveAt(pi);
        if (string.Equals(isGas ? selectedTName : selectedBName, deleted, StringComparison.OrdinalIgnoreCase))
        {
            if (isGas) selectedTName = ""; else selectedBName = "";
        }
        SavePresetsToDisk();
        RefreshPresetCombos();
    }

    string PromptText(string caption, string prompt, string initial)
    {
        using (var dlg = new Form())
        {
            dlg.Text = caption;
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.MaximizeBox = false;
            dlg.MinimizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.ClientSize = new Size(380, 132);
            dlg.BackColor = PanelBg;
            dlg.ForeColor = Fg;
            dlg.Font = new Font("Segoe UI", 10F);

            var lbl = new Label
            {
                Text = prompt,
                AutoSize = true,
                ForeColor = Muted,
                BackColor = Color.Transparent,
                Location = new Point(16, 14)
            };
            var tb = new TextBox
            {
                Text = initial ?? "",
                Location = new Point(16, 42),
                Width = 348,
                BackColor = ButtonBg,
                ForeColor = Fg,
                BorderStyle = BorderStyle.FixedSingle
            };
            var ok = MakeButton("OK", true);
            ok.AutoSize = false;
            ok.SetBounds(196, 86, 84, 30);
            ok.DialogResult = DialogResult.OK;
            var cancel = MakeButton("Отмена", false);
            cancel.AutoSize = false;
            cancel.SetBounds(288, 86, 84, 30);
            cancel.DialogResult = DialogResult.Cancel;

            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;
            dlg.Controls.Add(lbl);
            dlg.Controls.Add(tb);
            dlg.Controls.Add(ok);
            dlg.Controls.Add(cancel);
            tb.SelectAll();
            return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
        }
    }

    Panel MakeGroup(string title)
    {
        var p = new CarbonPanel
        {
            Dock = DockStyle.Fill,
            BackColor = PanelBg,
            Padding = new Padding(10, 15, 10, 15),
            AccentColor = Accent
        };
        return p;
    }

    Button MakeButton(string text, bool primary = true)
    {
        return new RaceButton(primary)
        {
            Text = text,
            AutoSize = false,
            Width = 110,
            Height = 32,
            Margin = new Padding(2),
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            AccessibleName = text
        };
    }

    Label MakeLabel(string text)
    {
        return new Label { Text = text, AutoSize = true, ForeColor = Muted, Font = new Font("Segoe UI", 10F, FontStyle.Regular), Margin = new Padding(0, 6, 8, 0) };
    }

    void MakeFocusable(ComboBox c, string accessibleName)
    {
        c.AccessibleName = accessibleName;
        c.Enter += (s, e) => c.BackColor = ButtonHover;
        c.Leave += (s, e) => c.BackColor = ButtonBg;
    }

    static int RawToAxis(int raw, int zero, int span)
    {
        if (span <= 0) return 0;
        double v = (double)(raw - zero) / span * 1023.0;
        if (v < 0) v = 0;
        else if (v > 1023) v = 1023;
        return (int)Math.Round(v);
    }

    void UpdateTelemetryUI()
    {
        if (rawBLabel == null || rawGLabel == null) return;

        string s = "raw: " + rawBVal;
        if (rawBLabel.Text != s) rawBLabel.Text = s;
        s = "axis: " + axisBVal;
        if (axisBLabel.Text != s) axisBLabel.Text = s;
        s = "raw: " + rawTVal;
        if (rawGLabel.Text != s) rawGLabel.Text = s;
        s = "axis: " + axisTVal;
        if (axisGLabel.Text != s) axisGLabel.Text = s;
        int rb = RawToAxis(rawBVal, zeroB, spanB);
        int rt = RawToAxis(rawTVal, zeroT, spanT);
        rawBBar.SetValue(rb);
        axisBBar.SetValue(axisBVal);
        rawGBar.SetValue(rt);
        axisGBar.SetValue(axisTVal);

        if (rb != lastRawBarB || axisBVal != lastAxisB)
        {
            lastRawBarB = rb;
            lastAxisB = axisBVal;
            if (curveBBox != null) curveBBox.Invalidate();
        }
        if (rt != lastRawBarT || axisTVal != lastAxisT)
        {
            lastRawBarT = rt;
            lastAxisT = axisTVal;
            if (curveGBox != null) curveGBox.Invalidate();
        }
    }

    void InvalidateGraphs()
    {
        if (curveBBox != null) curveBBox.Invalidate();
        if (curveGBox != null) curveGBox.Invalidate();
    }

    void RefreshPorts()
    {
        string selected = portCombo.SelectedItem as string;
        portCombo.Items.Clear();
        foreach (var p in SerialPort.GetPortNames())
            portCombo.Items.Add(p);
        if (portCombo.Items.Count > 0)
        {
            if (selected != null && portCombo.Items.Contains(selected))
                portCombo.SelectedItem = selected;
            else
                portCombo.SelectedIndex = 0;
        }
    }

    bool TryAutoConnect()
    {
        if (!autoConnectEnabled) return false;
        if (port != null && port.IsOpen)
        {
            autoConnectTimer.Stop();
            return true;
        }
        string pedalPort = FindPedalPort();
        if (string.IsNullOrEmpty(pedalPort)) return false;

        if (!portCombo.Items.Contains(pedalPort)) portCombo.Items.Add(pedalPort);
        portCombo.SelectedItem = pedalPort;
        Connect(true);
        if (port != null && port.IsOpen)
        {
            autoConnectTimer.Stop();
            statusLbl.Text = "Авто: " + pedalPort;
            statusLbl.ForeColor = Success;
            return true;
        }
        return false;
    }

    string FindPedalPort()
    {
        try
        {
            using (var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_PnPEntity"))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject obj in results)
                {
                    string pnp = (obj["PNPDeviceID"] ?? "").ToString().ToUpperInvariant();
                    if (!pnp.Contains("VID_1EAF") || !pnp.Contains("PID_5710") || !pnp.Contains("MI_01")) continue;
                    string name = (obj["Name"] ?? "").ToString();
                    int open = name.LastIndexOf('(');
                    int close = name.LastIndexOf(')');
                    if (open < 0 || close <= open) continue;
                    string token = name.Substring(open + 1, close - open - 1);
                    if (token.StartsWith("COM", StringComparison.OrdinalIgnoreCase)) return token.ToUpperInvariant();
                }
            }
        }
        catch { }
        return null;
    }

    void ToggleConnect()
    {
        if (port == null || !port.IsOpen) Connect(); else Disconnect();
    }

    void Connect(bool silent = false)
    {
        if (portCombo.SelectedItem == null)
        {
            if (!silent) MessageBox.Show("Выберите COM-порт");
            return;
        }
        try
        {
            port = new SerialPort(portCombo.SelectedItem.ToString(), 115200);
            port.ReadTimeout = 100;
            port.WriteTimeout = 100;
            port.DtrEnable = true;
            port.RtsEnable = true;
            port.Open();
        }
        catch (Exception e)
        {
            if (!silent) MessageBox.Show(e.Message, "Ошибка");
            port = null;
            if (silent)
            {
                statusLbl.Text = "Порт занят: " + portCombo.SelectedItem;
                statusLbl.ForeColor = Danger;
            }
            return;
        }
        running = true;
        reader = new Thread(ReaderLoop) { IsBackground = true };
        reader.Start();
        connectBtn.Text = "Отключить";
        statusLbl.Text = "Подключено: " + port.PortName;
        statusLbl.ForeColor = Success;
        Thread.Sleep(500);
        Send("PING");
        Send("STREAM ON");
        Get();
    }

    void Disconnect()
    {
        running = false;
        if (reader != null) reader.Join(1000);
        try { if (port != null && port.IsOpen) port.Close(); } catch { }
        port = null;
        connectBtn.Text = "Подключить";
        statusLbl.Text = "Отключено";
        statusLbl.ForeColor = Danger;
    }

    void Send(string cmd)
    {
        if (port == null || !port.IsOpen)
        {
            Log(">>> " + cmd + " (не подключено)");
            return;
        }
        try
        {
            lock (portLock) { port.WriteLine(cmd); }
            Log(">>> " + cmd);
        }
        catch (Exception e)
        {
            Log("Ошибка отправки: " + e.Message);
        }
    }

    void ReaderLoop()
    {
        var sb = new StringBuilder();
        while (running)
        {
            try
            {
                if (port != null && port.IsOpen && port.BytesToRead > 0)
                {
                    string chunk;
                    lock (portLock) { chunk = port.ReadExisting(); }
                    sb.Append(chunk);
                    while (sb.ToString().IndexOf('\n') >= 0)
                    {
                        string all = sb.ToString();
                        int idx = all.IndexOf('\n');
                        string line = all.Substring(0, idx).Trim();
                        sb.Remove(0, idx + 1);
                        if (line.Length > 0)
                            HandleLine(line);
                    }
                }
                else
                {
                    Thread.Sleep(20);
                }
            }
            catch (Exception e)
            {
                Invoke((Action)(() => Log("ERR " + e.Message)));
                break;
            }
        }
    }

    void HandleLine(string line)
    {
        if (line.StartsWith("DATA ") || line.StartsWith("STREAM "))
        {
            string payload = line.Substring(line.IndexOf(' ') + 1);
            ParseData(payload);
        }
    }

    void ParseData(string payload)
    {
        foreach (var tok in payload.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = tok.IndexOf('=');
            if (eq < 0) continue;
            string k = tok.Substring(0, eq);
            string v = tok.Substring(eq + 1);
            if (k == "customB" || k == "customT")
            {
                int[] arr = (k == "customB") ? customB : customG;
                var parts = v.Split(',');
                for (int i = 0; i < parts.Length && i < 5; i++)
                {
                    int pv;
                    if (int.TryParse(parts[i], out pv))
                    {
                        arr[i] = Math.Max(0, Math.Min(1023, pv));
                    }
                }
                if (curveBCombo != null) curveBBox.Invalidate();
                if (curveGCombo != null) curveGBox.Invalidate();
                continue;
            }
            int val;
            if (!int.TryParse(v, out val)) continue;

            if (k == "zB") zeroB = val;
            else if (k == "sB") spanB = val;
            else if (k == "zT") zeroT = val;
            else if (k == "sT") spanT = val;
            else if (k == "rawB") rawBVal = val;
            else if (k == "axB") axisBVal = val;
            else if (k == "rawT") rawTVal = val;
            else if (k == "axT") axisTVal = val;
            else if (k == "dB") Invoke((Action)(() => { isLoading = true; dzBTrack.Value = Math.Max(0, Math.Min(30, val)); dzBValue.Text = dzBTrack.Value.ToString(); isLoading = false; }));
            else if (k == "dT") Invoke((Action)(() => { isLoading = true; dzGTrack.Value = Math.Max(0, Math.Min(30, val)); dzGValue.Text = dzGTrack.Value.ToString(); isLoading = false; }));
            else if (k == "cB") Invoke((Action)(() => { isLoading = true; if (val >= 0 && val < curves.Length) curveBCombo.SelectedIndex = val; isLoading = false; }));
            else if (k == "cT") Invoke((Action)(() => { isLoading = true; if (val >= 0 && val < curves.Length) curveGCombo.SelectedIndex = val; isLoading = false; }));
        }
    }

    void Apply()
    {
        int cb = curveBCombo.SelectedIndex;
        int cg = curveGCombo.SelectedIndex;
        Send(string.Format("SET dzB={0} dzT={1} curveB={2} curveT={3}", dzBTrack.Value, dzGTrack.Value, cb, cg));
    }

    void Get()
    {
        Send("GET");
    }

    void Log(string text)
    {
        // лог отключён по желанию пользователя
    }

    void DrawCurve(Graphics g, int dzPercent, int curveType, Color color, bool isGas)
    {
        PictureBox box = isGas ? curveGBox : curveBBox;
        int w = box.Width;
        int h = box.Height;
        if (w < 40 || h < 40) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(GraphBg);

        int m = 16;
        int plotW = w - 2 * m;
        int plotH = h - 2 * m;

        using (var gridPen = new Pen(GraphGrid))
        {
            for (int i = 0; i <= 4; i++)
            {
                int x = m + i * plotW / 4;
                int y = m + i * plotH / 4;
                g.DrawLine(gridPen, x, m, x, m + plotH);
                g.DrawLine(gridPen, m, y, m + plotW, y);
            }
        }
        using (var axisPen = new Pen(Muted, 1.5f))
        {
            g.DrawLine(axisPen, m, m + plotH, m + plotW, m + plotH);
            g.DrawLine(axisPen, m, m, m, m + plotH);
        }
        using (var idPen = new Pen(Color.FromArgb(85, 200, 200, 200)) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(idPen, m, m + plotH, m + plotW, m);
        }

        const int steps = 100;
        var pts = new PointF[steps + 1];
        int[] custom = isGas ? customG : customB;
        if (curveType == 4)
        {
            for (int i = 0; i <= steps; i++)
            {
                float x = i / (float)steps;
                float seg = x * 4f;
                int k = Math.Min(3, (int)seg);
                float f = seg - k;
                float yval = (custom[k] + (custom[k + 1] - custom[k]) * f) / 1023f;
                pts[i] = new PointF(m + x * plotW, m + plotH - yval * plotH);
            }
        }
        else
        {
            float dz = dzPercent / 100f;
            for (int i = 0; i <= steps; i++)
            {
                float x = i / (float)steps;
                float yval;
                if (x <= dz) yval = 0f;
                else
                {
                    float u = (x - dz) / (1f - dz);
                    if (u < 0f) u = 0f;
                    else if (u > 1f) u = 1f;
                    yval = CurveShape(u, curveType);
                }
                pts[i] = new PointF(m + x * plotW, m + plotH - yval * plotH);
            }
        }

        using (var fill = new SolidBrush(Color.FromArgb(42, color)))
        {
            var poly = new PointF[steps + 3];
            poly[0] = new PointF(m, m + plotH);
            for (int i = 0; i <= steps; i++) poly[i + 1] = pts[i];
            poly[steps + 2] = new PointF(m + plotW, m + plotH);
            g.FillPolygon(fill, poly);
        }
        using (var pen = new Pen(color, 2.5f))
            g.DrawLines(pen, pts);

        if (curveType == 4)
        {
            for (int i = 0; i < 5; i++)
            {
                float px = m + (i / 4f) * plotW;
                float py = m + plotH - (custom[i] / 1023f) * plotH;
                g.FillEllipse(new SolidBrush(color), px - 5, py - 5, 10, 10);
                g.DrawEllipse(Pens.White, px - 5, py - 5, 10, 10);
            }
        }

        float markIn = isGas ? RawToAxis(rawTVal, zeroT, spanT) / 1023f : RawToAxis(rawBVal, zeroB, spanB) / 1023f;
        float markOut = (isGas ? axisTVal : axisBVal) / 1023f;
        markIn = Math.Max(0f, Math.Min(1f, markIn));
        markOut = Math.Max(0f, Math.Min(1f, markOut));
        float mx = m + markIn * plotW;
        float my = m + plotH - markOut * plotH;
        using (var guide = new Pen(Color.FromArgb(150, 255, 255, 255)) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(guide, mx, m, mx, m + plotH);
            g.DrawLine(guide, m, my, m + plotW, my);
        }
        g.FillEllipse(new SolidBrush(Color.FromArgb(245, 255, 255, 255)), mx - 6, my - 6, 12, 12);
        using (var markerPen = new Pen(color, 3f))
            g.DrawEllipse(markerPen, mx - 6, my - 6, 12, 12);
    }

    void OnCurveMouseDown(MouseEventArgs e, bool isGas)
    {
        if ((isGas ? curveGCombo.SelectedIndex : curveBCombo.SelectedIndex) != 4) return;
        PictureBox box = isGas ? curveGBox : curveBBox;
        int w = box.Width, h = box.Height;
        int m = 16;
        int plotW = w - 2 * m;
        int plotH = h - 2 * m;
        int[] custom = isGas ? customG : customB;
        int best = -1;
        float bestDist = 12f;
        for (int i = 0; i < 5; i++)
        {
            float px = m + (i / 4f) * plotW;
            float py = m + plotH - (custom[i] / 1023f) * plotH;
            float dx = e.X - px;
            float dy = e.Y - py;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        if (best >= 0)
        {
            dragIndex = best;
            dragIsGas = isGas;
        }
    }

    void OnCurveMouseMove(MouseEventArgs e, bool isGas)
    {
        if (dragIndex < 0 || dragIsGas != isGas) return;
        PictureBox box = isGas ? curveGBox : curveBBox;
        int w = box.Width, h = box.Height;
        int m = 16;
        int plotH = h - 2 * m;
        int[] custom = isGas ? customG : customB;
        int y = e.Y;
        int min = m;
        int max = m + plotH;
        if (y < min) y = min;
        if (y > max) y = max;
        int val = (int)Math.Round((max - y) / (float)plotH * 1023f);
        if (val < 0) val = 0;
        if (val > 1023) val = 1023;
        custom[dragIndex] = val;
        box.Invalidate();
    }

    void OnCurveMouseUp(MouseEventArgs e, bool isGas)
    {
        if (dragIndex < 0 || dragIsGas != isGas) return;
        dragIndex = -1;
        int[] custom = isGas ? customG : customB;
        string cmd = "SETCUSTOM " + (isGas ? "T " : "B ") + string.Join(",", Array.ConvertAll(custom, x => x.ToString()));
        Send(cmd);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x020A)
        {
            RaceSlider target = null;
            var mouse = Control.MousePosition;
            if (dzBTrack != null && dzBTrack.ClientRectangle.Contains(dzBTrack.PointToClient(mouse))) target = dzBTrack;
            else if (dzGTrack != null && dzGTrack.ClientRectangle.Contains(dzGTrack.PointToClient(mouse))) target = dzGTrack;
            if (target != null)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                target.Value += delta > 0 ? 1 : -1;
                m.Result = IntPtr.Zero;
                return;
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Disconnect();
        base.OnFormClosing(e);
    }
}

public class Program
{
    [STAThread]
    public static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
