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
using System.Globalization;
using System.Reflection;

[assembly: AssemblyVersion(MainForm.AppVersion + ".0")]
[assembly: AssemblyFileVersion(MainForm.AppVersion + ".0")]
[assembly: AssemblyInformationalVersion(MainForm.AppVersion)]
[assembly: AssemblyTitle("Racing Pedals")]
[assembly: AssemblyProduct("Racing Pedals")]

public partial class MainForm : Form
{
    const int PointCount = 9;
    const int AxisMax = 1023;
    const int UserCurve = 4;
    internal const string AppVersion = "1.2.5";
    const string ProtocolVersion = "1.1";
    const int ApplyDelayMs = 400;
    const int ResponseTimeoutMs = 1000;
    const int TelemetryTimeoutMs = 2000;

    enum LinkState { Version, Stream, Ready, Changing, Refreshing, Incompatible }

    sealed class Connection
    {
        public readonly SerialPort Port;
        public readonly Action<string> WriteLine;
        public volatile bool Closing;
        public LinkState State;
        public bool Confirmed;
        public int Attempts;
        public string Followup;
        public int? ApplySince, ResponseSince;
        public int LastTelemetry;
        public Connection(SerialPort port, Action<string> writeLine = null)
        {
            Port = port;
            WriteLine = writeLine ?? new Action<string>(port.WriteLine);
        }
    }

    Connection connection, closingConnection;
    bool closingForm, searchingPort;
    int connectionAttempt;

    RaceComboBox portCombo;
    Button connectBtn;
    Label statusLbl, commandLbl, firmwareLbl;
    ConnectionCheck connectionCheck;
    readonly ToolTip toolTips = new ToolTip();
    Icon appWindowIcon;
    Bitmap headerImage;
    Form settingsDialog;
    readonly List<Control> deviceControls = new List<Control>();

    // Brake (left)
    Label axisBLabel;
    DarkProgressBar rawBBar, axisBBar;
    Button cal0B, calMaxB;
    RaceSlider dzBTrack;
    Label dzBValue;
    ComboBox curveBCombo;
    RaceButton[] curveBBtns;
    PictureBox curveBBox;

    // Gas (right)
    Label axisGLabel;
    DarkProgressBar rawGBar, axisGBar;
    Button cal0G, calMaxG;
    RaceSlider dzGTrack;
    Label dzGValue;
    ComboBox curveGCombo;
    RaceButton[] curveGBtns;
    PictureBox curveGBox;

    Button resetBtn;
    Button resetCurveBBtn, resetCurveGBtn;

    string[] curves = { "Линейная", "Прогрессивная (x^2)", "Регрессивная (sqrt)", "S-кривая (smoothstep)", "Пользовательская (9 точек)" };

    int[] customB = LinearPoints();
    int[] customG = LinearPoints();
    int dragIndex = -1;
    int dragOriginal;
    int dragStartY;
    bool dragIsGas = false;
    bool isLoading = false;

    // Пресеты кастомных кривых (хранятся в файле рядом с приложением)
    class CurvePreset
    {
        public string Name;
        public int[] P;
    }
    sealed class PresetStore
    {
        public readonly string FileName;
        public List<CurvePreset> Items = new List<CurvePreset>();
        public string Selected = "";
        public string Path;

        public PresetStore(string fileName)
        {
            FileName = fileName;
        }
    }

    readonly PresetStore brakePresets = new PresetStore("curves-brake.txt");
    readonly PresetStore throttlePresets = new PresetStore("curves-throttle.txt");
    RaceComboBox presetBCombo, presetGCombo;
    bool presetsLoading = false;
    int rawBVal, rawTVal, axisBVal, axisTVal;
    int zeroB, spanB, zeroT, spanT;
    bool validB, validT;
    Label restBLabel, restGLabel;
    PointF? lastBrakeMarker, lastThrottleMarker;
    System.Windows.Forms.Timer uiTimer;
    System.Windows.Forms.Timer autoConnectTimer;
    bool autoConnectEnabled = true;

    static readonly bool HC = SystemInformation.HighContrast;

    static readonly Color Bg = HC ? SystemColors.Window : Color.FromArgb(2, 5, 8);
    static readonly Color PanelBg = HC ? SystemColors.Control : Color.FromArgb(13, 22, 28);
    static readonly Color Fg = HC ? SystemColors.WindowText : Color.FromArgb(255, 255, 255);
    static readonly Color Muted = HC ? SystemColors.ControlText : Color.FromArgb(170, 185, 192);
    static readonly Color OnAccent = HC ? SystemColors.HighlightText : Color.White;
    static readonly Color Brake = HC ? SystemColors.Highlight : Color.Red;
    static readonly Color Gas = HC ? SystemColors.Highlight : Color.FromArgb(167, 246, 23);
    static readonly Color Success = Gas;
    static readonly Color Danger = Brake;
    static readonly Color Border = HC ? SystemColors.ControlDark : Color.FromArgb(64, 83, 94);
    static readonly Color ButtonBg = HC ? SystemColors.ButtonFace : Color.FromArgb(24, 39, 48);
    static readonly Color ButtonHover = HC ? SystemColors.ButtonHighlight : Color.FromArgb(43, 62, 73);
    static readonly Color GraphBg = HC ? SystemColors.Window : Color.FromArgb(4, 11, 16);
    static readonly Color GraphGrid = HC ? SystemColors.ControlDark : Color.FromArgb(28, 40, 47);
    static readonly string[] CurveTitles = { "Линейная", "Прогрессивная", "Регрессивная", "S-кривая", "Пользовательская" };
    static readonly int[] CurveTileOrder = { 0, 2, 1, 3, 4 };

    static int[] LinearPoints()
    {
        var points = new int[PointCount];
        for (int i = 0; i < points.Length; ++i)
            points[i] = (i * AxisMax + (PointCount - 1) / 2) / (PointCount - 1);
        return points;
    }

    static float CurveShape(float x, int type)
    {
        switch (type)
        {
            case 1: return x * x;
            case 2: return (float)Math.Sqrt(x);
            case 3: return x * x * (3f - 2f * x);
            default: return x;
        }
    }

    static void DrawMiniCurve(Graphics g, Rectangle r, int type, int[] points, Color color)
    {
        float padX = Math.Min(Scaled(g.DpiX, 8), r.Width / 3f);
        float padY = Math.Min(Scaled(g.DpiY, 5), r.Height / 3f);
        bool user = type == UserCurve && points != null;
        var nodes = new PointF[user ? PointCount : 25];
        for (int i = 0; i < nodes.Length; i++)
        {
            float x = i / (float)(nodes.Length - 1);
            float y = user ? points[i] / (float)AxisMax : CurveShape(x, type);
            nodes[i] = new PointF(r.Left + padX + x * (r.Width - 2 * padX),
                r.Top + padY + (1f - y) * (r.Height - 2 * padY));
        }
        using (var pen = new Pen(color, Scaled(g.DpiX, 2.2f)) { LineJoin = LineJoin.Round })
        using (var brush = new SolidBrush(color))
        {
            g.DrawLines(pen, nodes);
            for (int i = 0; i < nodes.Length; i++)
                if (user || i == 0 || i == nodes.Length - 1)
                    FillDot(g, brush, nodes[i], Scaled(g.DpiX, i == 0 || i == nodes.Length - 1 ? 2.2f : 1.6f));
        }
    }

    static void FillDot(Graphics g, Brush brush, PointF center, float radius)
    {
        g.FillEllipse(brush, center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
    }

    class GraphitePanel : Panel
    {
        public Color AccentColor { get; set; }
        public bool RacingStripe { get; set; }

        public GraphitePanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            PaintSurface(e.Graphics, ClientRectangle, AccentColor, RacingStripe);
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
        bool pressed;
        public Color SelectionColor { get; set; }
        public Func<int[]> CurvePoints { get; set; }
        public ButtonGlyph Glyph { get; set; }
        public bool Primary { get; set; }
        bool selected;
        public bool Selected
        {
            get { return selected; }
            set
            {
                if (value == selected) return;
                selected = value;
                Invalidate();
            }
        }
        int curveIndex = -1;
        public int CurveIndex { get { return curveIndex; } set { curveIndex = value; } }

        public RaceButton(bool primary)
        {
            Primary = primary;
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor, true);
            SetStyle(ControlStyles.Opaque, false);
            UseVisualStyleBackColor = false;
            BackColor = Color.Transparent;
            MouseEnter += (s, e) => SetPaintState(ref hover, true);
            MouseLeave += (s, e) => SetPaintState(ref hover, false);
            MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) SetPaintState(ref pressed, true); };
            MouseCaptureChanged += (s, e) => { if (!Capture) SetPaintState(ref pressed, false); };
            MouseUp += (s, e) => { if (e.Button == MouseButtons.Left) SetPaintState(ref pressed, false); };
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Space) SetPaintState(ref pressed, true); };
            KeyUp += (s, e) => { if (e.KeyCode == Keys.Space) SetPaintState(ref pressed, false); };
            GotFocus += (s, e) => SetPaintState(ref focus, true);
            LostFocus += (s, e) => { SetPaintState(ref focus, false); SetPaintState(ref pressed, false); };
        }

        void SetPaintState(ref bool field, bool value)
        {
            if (field == value) return;
            field = value;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var r = ClientRectangle;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int inset = Pixels(g.DpiX, 2); // Leave room for the focus stroke and antialiasing.
            if (r.Width <= 2 * inset || r.Height <= 2 * inset) return;
            bool active = Enabled && (Primary || Selected);
            Color activeColor = SelectionColor.IsEmpty ? Brake : SelectionColor;
            Color fill = active ? activeColor : (Enabled && hover ? ButtonHover : ButtonBg);
            Color text = !Enabled ? (HC ? SystemColors.GrayText : Muted) : active ? OnAccent : Fg;
            var btnRect = Rectangle.Inflate(r, -inset, -inset);
            Color top = fill, middle = fill, bottom = fill;
            if (!HC)
            {
                bool green = active && activeColor == Gas;
                if (active && activeColor == Brake)
                {
                    top = pressed ? RedShade(164) : Brake;
                    middle = RedShade(pressed ? 115 : hover ? 211 : 180);
                    bottom = RedShade(pressed ? 66 : hover ? 119 : 95);
                }
                else
                {
                    top = green ? Color.FromArgb(65, 116, 0) : ControlPaint.Light(fill, .12f);
                    middle = green ? Color.FromArgb(45, 82, 0) : fill;
                    bottom = green ? Color.FromArgb(20, 40, 0) : pressed
                        ? Color.FromArgb(6, 12, 15) : Color.FromArgb(5, 12, 17);
                    if (green && hover) top = Color.FromArgb(73, 129, 0);
                    if (pressed) top = ControlPaint.Dark(top, .35f);
                    if (!Enabled) top = ButtonBg;
                }
            }
            using (var path = RoundedRect(btnRect, Pixels(g.DpiX, 8)))
            using (var br = new LinearGradientBrush(btnRect, top, bottom, 90f))
            using (var pen = new Pen(focus && Enabled ? Fg : active ? activeColor : Border,
                Scaled(g.DpiX, focus && Enabled ? 2 : 1)))
            {
                br.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { top, middle, bottom },
                    Positions = new[] { 0f, .38f, 1f }
                };
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }
            if (CurveIndex >= 0)
            {
                int plotHeight = r.Height / 2;
                int plotWidth = Math.Min(r.Width - 6, Pixels(g.DpiX, 56));
                DrawMiniCurve(g, new Rectangle((r.Width - plotWidth) / 2, 2, plotWidth, plotHeight),
                    CurveIndex, CurvePoints == null ? null : CurvePoints(), text);
                r.Y += plotHeight;
                r.Height -= plotHeight;
                string caption = Text;
                if (TextRenderer.MeasureText(g, caption, Font, Size.Empty, TextFormatFlags.NoPadding).Width > r.Width - 4)
                {
                    switch (CurveIndex)
                    {
                        case 1: caption = "Прогрес-\nсивная"; break;
                        case 2: caption = "Регрес-\nсивная"; break;
                        case UserCurve: caption = "Пользова-\nтельская"; break;
                    }
                }
                TextRenderer.DrawText(g, caption, Font, Rectangle.Inflate(r, -2, -1), text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
            else
                DrawButtonCaption(g, r, Text, Font, text, Glyph);
        }
    }

    class RaceSlider : Control
    {
        public Color Fill { get; set; }
        int min, max, val;
        bool dragging;
        public Func<bool> AllowInput { get; set; }

        bool CanChangeValue { get { return Enabled && (AllowInput == null || AllowInput()); } }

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
            MouseEnter += (s, e) => { if (CanChangeValue && !Focused) Focus(); };
        }

        Rectangle TrackRect()
        {
            var r = ClientRectangle;
            int inset = Math.Max(6, r.Height / 3);
            int height = Math.Max(4, r.Height / 2);
            return new Rectangle(inset, (r.Height - height) / 2, Math.Max(1, r.Width - 2 * inset), height);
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
            if (e.Button == MouseButtons.Left && CanChangeValue)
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
            if (dragging && CanChangeValue) SetFromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging) { dragging = false; Capture = false; }
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!CanChangeValue) return;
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

        protected override bool IsInputKey(Keys keyData)
        {
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Left:
                case Keys.Right:
                case Keys.Up:
                case Keys.Down:
                case Keys.Home:
                case Keys.End:
                case Keys.PageUp:
                case Keys.PageDown:
                    return true;
                default:
                    return base.IsInputKey(keyData);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (CanChangeValue) Value += e.Delta > 0 ? 1 : -1;
            base.OnMouseWheel(e);
        }

        const int WM_MOUSEWHEEL = 0x020A;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL && ClientRectangle.Contains(PointToClient(Control.MousePosition)))
            {
                if (CanChangeValue)
                {
                    int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                    Value += delta > 0 ? 1 : -1;
                }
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

            using (var path = RoundedRect(t, t.Height / 2))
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
                using (var path = RoundedRect(filled, Math.Min(filled.Width, filled.Height) / 2))
                using (var br = new SolidBrush(Enabled ? Fill : Muted))
                    g.FillPath(br, path);
            }

            int thumbSize = t.Height + Pixels(g.DpiX, 4);
            var thumbRect = new Rectangle(px - thumbSize / 2, t.Y + t.Height / 2 - thumbSize / 2, thumbSize, thumbSize);
            using (var br = new SolidBrush(Enabled ? Fill : ButtonHover)) g.FillEllipse(br, thumbRect);
            using (var pen = new Pen(Focused ? Fg : Border, Focused ? 2 : 1)) g.DrawEllipse(pen, thumbRect);
        }
    }

    class GraphBox : PictureBox
    {
        public GraphBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = HC ? GraphBg : Color.Transparent;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (HC || Width < 2 || Height < 2)
            {
                base.OnPaintBackground(e);
                return;
            }

            var g = e.Graphics;
            // Keep the card's stripe visible at the left edge; blend only after its glow has faded.
            int fadeStart = Pixels(g.DpiX, 23);
            int fadeEnd = Pixels(g.DpiX, 42);
            if (e.ClipRectangle.Left < fadeEnd)
            {
                var state = g.Save();
                g.SetClip(new Rectangle(0, 0, fadeEnd, Height), CombineMode.Intersect);
                base.OnPaintBackground(e);
                g.Restore(state);
                var fadeBounds = Rectangle.FromLTRB(fadeStart, 0, fadeEnd, Height);
                using (var fade = new LinearGradientBrush(fadeBounds, Color.FromArgb(0, GraphBg), GraphBg, 0f))
                    g.FillRectangle(fade, fadeBounds);
            }
            if (Width > fadeEnd)
                using (var background = new SolidBrush(GraphBg))
                    g.FillRectangle(background, fadeEnd, 0, Width - fadeEnd, Height);
        }
    }

    class DarkProgressBar : Control
    {
        readonly Color fill;
        public int Value { get; private set; }

        public DarkProgressBar(Color fill)
        {
            this.fill = fill;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.DoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            AccessibleRole = AccessibleRole.ProgressBar;
        }

        public void SetValue(int value)
        {
            int v = Math.Max(0, Math.Min(AxisMax, value));
            if (Value == v) return;
            Value = v;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var r = ClientRectangle;
            var g = e.Graphics;
            if (r.Width < 2 || r.Height < 2) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundedRect(r, r.Height / 2))
            using (var bg = new SolidBrush(Border))
            {
                g.FillPath(bg, path);
                g.SetClip(path, CombineMode.Intersect);
            }
            if (Value > 0)
            {
                int w = (int)Math.Round(Value / (double)AxisMax * r.Width);
                if (w == 0) return;
                var bar = new Rectangle(0, 0, w, r.Height);
                using (var path = RoundedRect(bar, Math.Min(w, r.Height) / 2))
                using (var br = new LinearGradientBrush(bar, fill,
                    HC ? fill : fill == Brake ? RedShade(201) : ControlPaint.Dark(fill, .18f), 90f))
                    g.FillPath(br, path);
            }
        }
    }

    public MainForm()
    {
        Text = "Racing Pedals v" + AppVersion;
        try
        {
            appWindowIcon = Icon.ExtractAssociatedIcon(typeof(MainForm).Assembly.Location);
            if (appWindowIcon != null)
            {
                Icon = appWindowIcon;
                headerImage = appWindowIcon.ToBitmap();
            }
        }
        catch { }
        Size = new Size(1220, 850);
        MinimumSize = new Size(800, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10F);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Bg;
        ForeColor = Fg;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);

        autoConnectTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        autoConnectTimer.Tick += (s, e) => TryAutoConnect();

        uiTimer = new System.Windows.Forms.Timer { Interval = 16 };
        uiTimer.Tick += (s, e) => UpdateTelemetryUI();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10, 8, 10, 10),
            BackColor = Bg
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));
        Controls.Add(root);

        var header = new GraphitePanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(14, 5, 12, 5), BackColor = Color.Transparent };
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var brandLbl = new Label
        {
            Text = "RACING PEDALS",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = Fg,
            Font = new Font("Segoe UI", 20F, FontStyle.Bold | FontStyle.Italic),
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 12, 0)
        };
        var brand = new TableLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left, ColumnCount = 2,
            BackColor = Color.Transparent, Margin = Padding.Empty };
        brand.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        brand.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        if (headerImage != null)
            brand.Controls.Add(new PictureBox { Image = headerImage, Size = new Size(36, 36), SizeMode = PictureBoxSizeMode.Zoom,
                Anchor = AnchorStyles.Left, BackColor = Color.Transparent, Margin = new Padding(0, 0, 8, 0) }, 0, 0);
        brand.Controls.Add(brandLbl, 1, 0);
        top.Controls.Add(brand, 0, 0);

        statusLbl = new LinkStatusLabel { Text = "Отключено", BackColor = Color.Transparent };
        statusLbl.AutoSize = false;
        statusLbl.AutoEllipsis = true;
        statusLbl.Dock = DockStyle.Fill;
        statusLbl.TextAlign = ContentAlignment.MiddleRight;
        statusLbl.ForeColor = Danger;
        statusLbl.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        statusLbl.Margin = Padding.Empty;
        statusLbl.TextChanged += (s, e) => toolTips.SetToolTip(statusLbl, statusLbl.Text);
        var linkArea = new Panel { Dock = DockStyle.Fill,
            BackColor = Color.Transparent, Margin = new Padding(0, 0, 8, 0) };
        linkArea.Controls.Add(statusLbl);
        commandLbl = MakeLabel("");
        commandLbl.AutoSize = false;
        commandLbl.AutoEllipsis = true;
        commandLbl.Font = new Font("Segoe UI", 8F);
        commandLbl.TextAlign = ContentAlignment.MiddleRight;
        commandLbl.Margin = Padding.Empty;
        linkArea.Controls.Add(commandLbl);
        commandLbl.BringToFront();
        linkArea.Resize += (s, e) =>
        {
            int height = commandLbl.Font.Height;
            commandLbl.SetBounds(0, linkArea.ClientSize.Height - height, linkArea.ClientSize.Width, height);
        };
        top.Controls.Add(linkArea, 1, 0);

        var settingsBtn = MakeButton("Настройки", false, ButtonGlyph.Settings);
        settingsBtn.Width = 118;
        settingsBtn.Height = 34;
        settingsBtn.Anchor = AnchorStyles.Right;
        top.Controls.Add(settingsBtn, 2, 0);
        var aboutBtn = MakeButton("О программе", false, ButtonGlyph.Info);
        aboutBtn.Size = new Size(132, 34);
        aboutBtn.Anchor = AnchorStyles.Right;
        aboutBtn.Click += (s, e) => ShowAboutDialog();
        top.Controls.Add(aboutBtn, 3, 0);

        settingsDialog = CreateSettingsDialog();
        settingsBtn.Click += (s, e) => ShowOwnedDialog(settingsDialog);
        header.Controls.Add(top);
        root.Controls.Add(header, 0, 0);

        // ---- pedals row: brake left, gas right ----
        LoadPresets(brakePresets);
        LoadPresets(throttlePresets);
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0, 7, 0, 7), BackColor = Bg };
        var pedals = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent,
            Margin = Padding.Empty, MinimumSize = new Size(0, 530) };
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        pedals.Controls.Add(MakePedalPanel("ТОРМОЗ", false), 0, 0);
        pedals.Controls.Add(MakePedalPanel("ГАЗ", true), 1, 0);
        viewport.Controls.Add(pedals);
        root.Controls.Add(viewport, 0, 1);
        viewport.Resize += (s, e) => FitPedalColumns(viewport, pedals);
        Load += (s, e) => FitPedalColumns(viewport, pedals);

        var footer = new GraphitePanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(14, 6, 12, 6), BackColor = Color.Transparent };
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var info = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 1,
            BackColor = Color.Transparent, Margin = Padding.Empty };
        info.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int i = 0; i < 5; ++i) info.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        connectionCheck = new ConnectionCheck { Size = new Size(23, 23), Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 8, 0) };
        info.Controls.Add(connectionCheck, 0, 0);
        info.Controls.Add(MakeFooterLabel("Контроллер: STM32F103"), 1, 0);
        info.Controls.Add(MakeFooterDivider(), 2, 0);
        firmwareLbl = MakeFooterLabel("Прошивка: —");
        firmwareLbl.AutoSize = false;
        firmwareLbl.AutoEllipsis = true;
        firmwareLbl.Size = new Size(128, 22);
        info.Controls.Add(firmwareLbl, 3, 0);
        info.Controls.Add(MakeFooterDivider(), 4, 0);
        var appLabel = MakeFooterLabel("Приложение: v" + AppVersion);
        appLabel.AutoSize = false;
        appLabel.AutoEllipsis = true;
        appLabel.Dock = DockStyle.Fill;
        info.Controls.Add(appLabel, 5, 0);
        bottom.Controls.Add(info, 0, 0);
        resetBtn = MakeButton("Сбросить все настройки", true, ButtonGlyph.Reset);
        resetBtn.Size = new Size(221, 36);
        resetBtn.Anchor = AnchorStyles.Right;
        resetBtn.Click += (s, e) => ConfirmDeviceCommand("RESET", ConfirmReset);
        deviceControls.Add(resetBtn);
        bottom.Controls.Add(resetBtn, 1, 0);
        footer.Controls.Add(bottom);
        root.Controls.Add(footer, 0, 2);
        
        SetDeviceEditing();
        RefreshPorts();
        Shown += (s, e) =>
        {
            Rectangle work = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, work.Width), Math.Min(MinimumSize.Height, work.Height));
            Size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
            Location = new Point(Math.Max(work.Left, Math.Min(Left, work.Right - Width)),
                                 Math.Max(work.Top, Math.Min(Top, work.Bottom - Height)));
            uiTimer.Start();
            autoConnectTimer.Start();
            statusLbl.Text = "Ожидание педалей…";
            statusLbl.ForeColor = Muted;
            TryAutoConnect();
        };
    }

    Panel MakePedalPanel(string title, bool isGas)
    {
        var p = new GraphitePanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Padding = new Padding(16, 10, 12, 10),
            Margin = new Padding(4),
            AccentColor = isGas ? Gas : Brake,
            RacingStripe = true
        };

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.Transparent, Padding = new Padding(0), Margin = new Padding(0) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); // title
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 24)); // raw scale
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 24)); // axis scale
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 66)); // calibration and dead zone
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 65)); // mode selection
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100F)); // graph
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 21)); // idle value
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 39)); // presets

        Color pedalColor = isGas ? Gas : Brake;
        var titleRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            BackColor = Color.Transparent, Margin = Padding.Empty };
        titleRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        var pedalMark = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
        pedalMark.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int size = Pixels(e.Graphics.DpiX, 28);
            DrawButtonGlyph(e.Graphics, 0, (pedalMark.Height - size) / 2 - 2, size, pedalColor, ButtonGlyph.Pedal);
        };
        titleRow.Controls.Add(pedalMark, 0, 0);
        var titleLbl = new Label
        {
            Text = title,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 19F, FontStyle.Bold),
            ForeColor = Fg,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        titleRow.Controls.Add(titleLbl, 1, 0);
        var axisValue = new AxisPercentLabel { Text = "0%", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Segoe UI", 26F, FontStyle.Bold), ForeColor = pedalColor, BackColor = Color.Transparent,
            AccessibleName = title + " — AXIS", Margin = Padding.Empty };
        if (isGas) axisGLabel = axisValue; else axisBLabel = axisValue;
        titleRow.Controls.Add(axisValue, 2, 0);
        t.Controls.Add(titleRow, 0, 0);

        var rawRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 1) };
        rawRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        rawRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var rawCap = new Label { Text = "RAW:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Fg, BackColor = Color.Transparent, Margin = Padding.Empty };
        rawRow.Controls.Add(rawCap, 0, 0);
        var rawBar = new DarkProgressBar(Muted) { Dock = DockStyle.Fill, AccessibleName = title + " — RAW" };
        if (isGas) rawGBar = rawBar; else rawBBar = rawBar;
        rawRow.Controls.Add(rawBar, 1, 0);
        t.Controls.Add(rawRow, 0, 1);

        var axisRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 1, 0, 2) };
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var axisCap = new Label { Text = "AXIS:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = pedalColor, BackColor = Color.Transparent, Margin = Padding.Empty };
        axisRow.Controls.Add(axisCap, 0, 0);
        var axisBar = new DarkProgressBar(pedalColor) { Dock = DockStyle.Fill, AccessibleName = title + " — шкала AXIS" };
        if (isGas) axisGBar = axisBar; else axisBBar = axisBar;
        axisRow.Controls.Add(axisBar, 1, 0);
        t.Controls.Add(axisRow, 0, 2);

        var restLabel = new Label { Dock = DockStyle.Fill, ForeColor = Fg, BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        if (isGas) restGLabel = restLabel; else restBLabel = restLabel;
        t.Controls.Add(restLabel, 0, 6);

        var calibration = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2,
            BackColor = Color.Transparent, Margin = new Padding(0, 5, 0, 4) };
        calibration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        calibration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        calibration.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        calibration.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        calibration.Controls.Add(MakeLabel("Калибровка"), 0, 0);
        t.Controls.Add(calibration, 0, 3);
        var calRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, 0, 7, 0) };
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43F));
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57F));
        Button b0, b1;
        if (isGas)
        {
            cal0G = MakeButton("Ноль", false, ButtonGlyph.Crosshair);
            cal0G.Dock = DockStyle.Fill;
            cal0G.Margin = new Padding(0, 1, 2, 1);
            cal0G.Click += (s, e) => SendChange("CAL0 T");
            calMaxG = MakeButton("Максимум", false, ButtonGlyph.Gauge);
            calMaxG.Dock = DockStyle.Fill;
            calMaxG.Margin = new Padding(2, 1, 0, 1);
            calMaxG.Click += (s, e) => SendChange("CALMAX T");
            b0 = cal0G; b1 = calMaxG;
        }
        else
        {
            cal0B = MakeButton("Ноль", false, ButtonGlyph.Crosshair);
            cal0B.Dock = DockStyle.Fill;
            cal0B.Margin = new Padding(0, 1, 2, 1);
            cal0B.Click += (s, e) => SendChange("CAL0 B");
            calMaxB = MakeButton("Максимум", false, ButtonGlyph.Gauge);
            calMaxB.Dock = DockStyle.Fill;
            calMaxB.Margin = new Padding(2, 1, 0, 1);
            calMaxB.Click += (s, e) => SendChange("CALMAX B");
            b0 = cal0B; b1 = calMaxB;
        }
        calRow.Controls.Add(b0, 0, 0);
        calRow.Controls.Add(b1, 1, 0);
        deviceControls.Add(b0);
        deviceControls.Add(b1);
        calibration.Controls.Add(calRow, 0, 1);

        var dzLabel = MakeLabel("Мёртвая зона");
        dzLabel.Margin = new Padding(8, 6, 0, 0);
        toolTips.SetToolTip(dzLabel, "Начальный участок хода педали. Диапазон: 0–30%.");
        calibration.Controls.Add(dzLabel, 1, 0);
        calibration.Paint += (s, e) =>
        {
            int x = dzLabel.Left - dzLabel.Margin.Left;
            using (var divider = new Pen(Border))
                e.Graphics.DrawLine(divider, x, 6, x, calibration.Height - 4);
        };

        var dzRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(8, 2, 0, 3) };
        dzRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        dzRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        dzRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        if (isGas)
        {
            dzGTrack = new RaceSlider { Minimum = 0, Maximum = 30, Fill = Gas, Dock = DockStyle.Fill, AccessibleName = title + " — мёртвая зона" };
            dzGTrack.ValueChanged += (s, e) =>
            {
                dzGValue.Text = dzGTrack.Value + "%";
                if (isLoading) return;
                QueueApply();
                InvalidateCurve(true, false);
            };
            dzGValue = new Label { Text = "0%", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = Gas, Margin = Padding.Empty };
            dzRow.Controls.Add(dzGTrack, 0, 0);
            dzRow.Controls.Add(dzGValue, 1, 0);
        }
        else
        {
            dzBTrack = new RaceSlider { Minimum = 0, Maximum = 30, Fill = Brake, Dock = DockStyle.Fill, AccessibleName = title + " — мёртвая зона" };
            dzBTrack.ValueChanged += (s, e) =>
            {
                dzBValue.Text = dzBTrack.Value + "%";
                if (isLoading) return;
                QueueApply();
                InvalidateCurve(false, false);
            };
            dzBValue = new Label { Text = "0%", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, ForeColor = Brake, Margin = Padding.Empty };
            dzRow.Controls.Add(dzBTrack, 0, 0);
            dzRow.Controls.Add(dzBValue, 1, 0);
        }
        calibration.Controls.Add(dzRow, 1, 1);
        deviceControls.Add(isGas ? dzGTrack : dzBTrack);
        (isGas ? dzGTrack : dzBTrack).AllowInput = () => CanEditDevice;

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

        var curveBtns = new RaceButton[CurveTitles.Length];
        var selector = new TableLayoutPanel
        {
            ColumnCount = 5,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 4, 0, 4)
        };
        for (int i = 0; i < 5; i++) selector.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20F));
        selector.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int column = 0; column < CurveTileOrder.Length; column++)
        {
            int idx = CurveTileOrder[column];
            var b = new RaceButton(false)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(1, 0, 1, 0),
                Font = new Font("Segoe UI", 8F),
                Text = CurveTitles[idx],
                AccessibleName = title + " — " + curves[idx],
                Selected = idx == 0,
                SelectionColor = pedalColor,
                CurveIndex = idx,
                CurvePoints = idx == UserCurve ? (Func<int[]>)(() => isGas ? customG : customB) : null
            };
            toolTips.SetToolTip(b, curves[idx]);
            b.Click += (s, e) => { if (CanEditDevice) curveCombo.SelectedIndex = idx; };
            curveBtns[idx] = b;
            deviceControls.Add(b);
            selector.Controls.Add(b, column, 0);
        }
        if (isGas) curveGBtns = curveBtns; else curveBBtns = curveBtns;

        curveCombo.SelectedIndexChanged += (s, e) =>
        {
            var btns = isGas ? curveGBtns : curveBBtns;
            if (btns != null)
                for (int i = 0; i < btns.Length; i++) btns[i].Selected = (i == curveCombo.SelectedIndex);
            if (!isLoading)
            {
                QueueApply();
                UpdateCurveResetButtons();
                InvalidateCurve(isGas, false);
            }
        };
        t.Controls.Add(selector, 0, 4);

        GraphBox box = new GraphBox { Dock = DockStyle.Fill,
            MinimumSize = new Size(100, 120), Cursor = Cursors.Hand, Margin = Padding.Empty };
        box.Resize += (s, e) => box.Invalidate();
        box.MouseCaptureChanged += (s, e) => { if (!box.Capture && dragIsGas == isGas) CancelDrag(); };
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
        t.Controls.Add(box, 0, 5);

        // ---- preset row (under the graph): choose / save / delete custom curves ----
        var presetRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 4, 0, 1)
        };
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));

        var presetCombo = new RaceComboBox
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9F),
            Margin = new Padding(0, 1, 4, 1),
            AccessibleName = title + " — пресеты кривых"
        };

        var savePresetBtn = MakeButton("Сохранить", false, ButtonGlyph.Save);
        savePresetBtn.AutoSize = false;
        savePresetBtn.Width = 79;
        savePresetBtn.Height = 28;
        savePresetBtn.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        savePresetBtn.Margin = new Padding(0, 1, 4, 1);
        savePresetBtn.AccessibleName = title + " — сохранить пресет";
        savePresetBtn.Click += (s, e) => SaveCurrentAsPreset(isGas, suggested =>
            PromptText("Новый пресет", "Название пресета:", suggested), ConfirmPresetOverwrite);
        deviceControls.Add(presetCombo);
        deviceControls.Add(savePresetBtn);

        var delPresetBtn = MakeButton("✕", false);
        delPresetBtn.AutoSize = false;
        delPresetBtn.Width = 29;
        delPresetBtn.Height = 28;
        delPresetBtn.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        delPresetBtn.Margin = new Padding(0, 1, 0, 1);
        delPresetBtn.AccessibleName = title + " — удалить пресет";
        delPresetBtn.Click += (s, e) => DeleteSelectedPreset(presetCombo, isGas, ConfirmPresetDeletion);

        var resetCurveBtn = MakeButton("Сброс кривой", false, ButtonGlyph.Reset);
        resetCurveBtn.Font = savePresetBtn.Font;
        resetCurveBtn.Width = TextRenderer.MeasureText(resetCurveBtn.Text, resetCurveBtn.Font).Width + 12;
        resetCurveBtn.Height = 28;
        resetCurveBtn.Margin = new Padding(2, 1, 0, 1);
        resetCurveBtn.AccessibleName = title + " — сброс кривой";
        resetCurveBtn.Click += (s, e) => ResetCustomCurve(isGas);
        if (isGas) resetCurveGBtn = resetCurveBtn; else resetCurveBBtn = resetCurveBtn;

        presetRow.Controls.Add(presetCombo, 0, 0);
        presetRow.Controls.Add(savePresetBtn, 1, 0);
        presetRow.Controls.Add(delPresetBtn, 2, 0);
        presetRow.Controls.Add(resetCurveBtn, 3, 0);
        t.Controls.Add(presetRow, 0, 7);

        if (isGas) presetGCombo = presetCombo; else presetBCombo = presetCombo;
        int previousPresetIndex = -1;
        presetCombo.SelectedIndexChanged += (s, e) =>
        {
            if (!presetsLoading && !CanEditDevice)
            {
                presetsLoading = true;
                try { presetCombo.SelectedIndex = previousPresetIndex; }
                finally { presetsLoading = false; }
                return;
            }
            previousPresetIndex = presetCombo.SelectedIndex;
            if (presetsLoading) return;
            if (presetCombo.SelectedIndex > 0) ApplyPreset(presetCombo, isGas);
        };
        FillPresetCombo(presetCombo, isGas);

        p.Controls.Add(t);
        return p;
    }

    // ================= пресеты кастомных кривых =================

    PresetStore GetPresetStore(bool isGas)
    {
        return isGas ? throttlePresets : brakePresets;
    }

    static string PresetFile(PresetStore store)
    {
        if (store.Path != null) return store.Path;
        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        string candidate = Path.Combine(dir, store.FileName);
        try
        {
            // проверяем, что каталог приложения доступен на запись
            using (var fs = new FileStream(candidate, FileMode.Append, FileAccess.Write)) { }
            store.Path = candidate;
        }
        catch
        {
            string ad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RacingPedals");
            Directory.CreateDirectory(ad);
            store.Path = Path.Combine(ad, store.FileName);
        }
        return store.Path;
    }

    void LoadPresets(PresetStore store)
    {
        try
        {
            string path = PresetFile(store);
            if (!File.Exists(path)) return;
            var items = new List<CurvePreset>();
            string selected = "";
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                int bar = line.IndexOf('|');
                const string selection = "# selected=";
                if (bar < 0 && line.StartsWith(selection, StringComparison.Ordinal))
                {
                    selected = line.Substring(selection.Length).Trim();
                    continue;
                }
                if (bar <= 0) continue;
                string name = line.Substring(0, bar).Trim();
                int[] pts;
                if (name.Length == 0 || !TryPoints(line.Substring(bar + 1), out pts)) continue;
                items.Add(new CurvePreset { Name = name, P = pts });
            }
            store.Items = items;
            store.Selected = selected;
        }
        catch { }
    }

    bool SavePresetsToDisk(PresetStore store, List<CurvePreset> items, string selected)
    {
        string temporary = null;
        try
        {
            string path = PresetFile(store);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var lines = new List<string>();
            lines.Add("# Racing Pedals — пресеты кастомных кривых (9 точек, 0..1023)");
            lines.Add("# selected=" + selected);
            foreach (var p in items)
                lines.Add(p.Name + "|" + string.Join(",", Array.ConvertAll(p.P, x => x.ToString())));
            File.WriteAllLines(temporary, lines.ToArray(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            store.Items = items;
            store.Selected = selected;
            return true;
        }
        catch (Exception ex)
        {
            ShowMessageDialog(this, "Пресеты", "Не удалось сохранить пресеты:\n" + ex.Message, ButtonGlyph.Warning);
            return false;
        }
        finally
        {
            if (temporary != null && File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    void FillPresetCombo(RaceComboBox combo, bool isGas)
    {
        if (combo == null) return;
        combo.CancelPopup();
        var store = GetPresetStore(isGas);
        bool prev = presetsLoading;
        presetsLoading = true;
        combo.BeginUpdate();
        try
        {
            combo.Items.Clear();
            combo.Items.Add("Новый пресет");
            foreach (var p in store.Items) combo.Items.Add(p.Name);
            combo.SelectedIndex = store.Items.FindIndex(p =>
                string.Equals(p.Name, store.Selected, StringComparison.OrdinalIgnoreCase)) + 1;
        }
        finally
        {
            presetsLoading = prev;
            combo.EndUpdate();
        }
    }

    void SyncPresetSelection(bool isGas)
    {
        RaceComboBox combo = isGas ? presetGCombo : presetBCombo;
        ComboBox mode = isGas ? curveGCombo : curveBCombo;
        var store = GetPresetStore(isGas);
        int[] points = isGas ? customG : customB;
        int index = mode.SelectedIndex == UserCurve ? store.Items.FindIndex(p =>
            string.Equals(p.Name, store.Selected, StringComparison.OrdinalIgnoreCase) && SamePoints(p.P, points)) : -1;
        if (combo.CommittedIndex == index + 1) return;
        combo.CancelPopup();
        bool prev = presetsLoading;
        presetsLoading = true;
        combo.SelectedIndex = index + 1;
        presetsLoading = prev;
    }

    void FitPedalColumns(Panel viewport, TableLayoutPanel pedals)
    {
        int height = pedals.MinimumSize.Height;
        int width = viewport.Width;
        if (viewport.Height < height)
            width -= SystemInformation.VerticalScrollBarWidth;
        pedals.Size = new Size(Math.Max(1, width), Math.Max(height, viewport.Height));
        viewport.PerformLayout();
    }

    void ConfirmDeviceCommand(string command, Func<bool> confirm)
    {
        if (!CanEditDevice) return;
        Connection session = connection;
        if (confirm() && session == connection) SendChange(command);
    }

    static bool SamePoints(int[] left, int[] right)
    {
        for (int i = 0; i < PointCount; ++i)
            if (left[i] != right[i]) return false;
        return true;
    }

    static string SetCustomCommand(bool isGas, int[] points)
    {
        return "SETCUSTOM " + (isGas ? "T " : "B ") +
               string.Join(",", Array.ConvertAll(points, x => x.ToString(CultureInfo.InvariantCulture)));
    }

    void ApplyPreset(ComboBox combo, bool isGas)
    {
        int pi = combo.SelectedIndex - 1;
        var store = GetPresetStore(isGas);
        if (pi < 0 || pi >= store.Items.Count) return;
        var curveCombo = isGas ? curveGCombo : curveBCombo;
        CurvePreset preset = store.Items[pi];
        string followup = curveCombo.SelectedIndex == UserCurve ? null :
            "SET curve" + (isGas ? "T" : "B") + "=4";
        if (!SendChange(SetCustomCommand(isGas, preset.P), followup))
        {
            SyncPresetSelection(isGas);
            return;
        }
        if (!string.Equals(store.Selected, preset.Name, StringComparison.OrdinalIgnoreCase) &&
            !SavePresetsToDisk(store, store.Items, preset.Name))
            store.Selected = preset.Name;
        Array.Copy(preset.P, isGas ? customG : customB, PointCount);
        isLoading = true;
        curveCombo.SelectedIndex = UserCurve;
        isLoading = false;
        InvalidateCurve(isGas, true);
    }

    void ResetCustomCurve(bool isGas)
    {
        if ((isGas ? curveGCombo : curveBCombo).SelectedIndex != UserCurve) return;
        SendChange(SetCustomCommand(isGas, LinearPoints()));
    }

    void SaveCurrentAsPreset(bool isGas, Func<string, string> prompt, Func<string, bool> confirmOverwrite)
    {
        if (!CanEditDevice) return;
        int[] points = (int[])(isGas ? customG : customB).Clone();
        var combo = isGas ? presetGCombo : presetBCombo;
        var store = GetPresetStore(isGas);
        int selected = combo != null ? combo.SelectedIndex - 1 : -1;
        var items = new List<CurvePreset>(store.Items);
        int target = selected;
        string name;

        if (selected >= 0 && selected < items.Count)
        {
            name = items[selected].Name;
        }
        else
        {
            string suggested = (isGas ? "Газ" : "Тормоз") + " " + DateTime.Now.ToString("dd.MM HH:mm");
            name = prompt(suggested);
            if (name == null) return;
            name = name.Trim().Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
            if (name.Length == 0) return;

            target = items.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target >= 0) name = items[target].Name;
        }
        if (target >= 0 && !confirmOverwrite(name)) return;
        var preset = new CurvePreset { Name = name, P = points };
        if (target >= 0) items[target] = preset;
        else items.Add(preset);
        if (SavePresetsToDisk(store, items, name)) FillPresetCombo(combo, isGas);
    }

    void DeleteSelectedPreset(RaceComboBox combo, bool isGas, Func<string, bool> confirm)
    {
        int pi = combo.SelectedIndex - 1;
        var store = GetPresetStore(isGas);
        if (pi < 0 || pi >= store.Items.Count)
        {
            ShowMessageDialog(this, "Пресеты", "Сначала выберите пресет из списка.", ButtonGlyph.Info);
            return;
        }
        string deleted = store.Items[pi].Name;
        if (!confirm(deleted)) return;
        var items = new List<CurvePreset>(store.Items);
        items.RemoveAt(pi);
        string selected = string.Equals(store.Selected, deleted, StringComparison.OrdinalIgnoreCase) ? "" : store.Selected;
        if (SavePresetsToDisk(store, items, selected)) FillPresetCombo(combo, isGas);
    }

    Button MakeButton(string text, bool primary = true, ButtonGlyph glyph = ButtonGlyph.None)
    {
        return new RaceButton(primary)
        {
            Text = text,
            AutoSize = false,
            Width = 110,
            Height = 32,
            Margin = new Padding(2),
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            AccessibleName = text,
            Glyph = glyph
        };
    }

    Label MakeLabel(string text)
    {
        return new Label { Text = text, AutoSize = true, ForeColor = Fg, Font = new Font("Segoe UI", 10F, FontStyle.Regular), Margin = new Padding(0, 6, 8, 0) };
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
        ProcessConnectionTimers(connection, Environment.TickCount);

        axisBLabel.Text = AxisPercent(axisBVal);
        axisGLabel.Text = AxisPercent(axisTVal);
        int rb = validB ? RawToAxis(rawBVal, zeroB, spanB) : 0;
        int rt = validT ? RawToAxis(rawTVal, zeroT, spanT) : 0;
        rawBBar.SetValue(rb);
        axisBBar.SetValue(axisBVal);
        rawGBar.SetValue(rt);
        axisGBar.SetValue(axisTVal);

        UpdateCurveMarkers();
    }

    static string AxisPercent(int value)
    {
        return ((value * 100 + AxisMax / 2) / AxisMax).ToString(CultureInfo.InvariantCulture) + "%";
    }

    void InvalidateCurve(bool isGas, bool pointsChanged)
    {
        var graph = isGas ? curveGBox : curveBBox;
        if (graph != null) graph.Invalidate();
        var buttons = isGas ? curveGBtns : curveBBtns;
        if (pointsChanged && buttons != null) buttons[UserCurve].Invalidate();
        UpdateRestLabel(isGas ? restGLabel : restBLabel, isGas ? curveGCombo : curveBCombo, isGas ? customG : customB);
    }

    static void UpdateRestLabel(Label label, ComboBox mode, int[] points)
    {
        if (label == null || mode == null) return;
        string text = mode.SelectedIndex == UserCurve && points[0] > 0
            ? string.Format("В покое: {0:F1} %", 100.0 * points[0] / AxisMax) : "";
        if (label.Text != text) label.Text = text;
    }

    PointF? CurveMarker(bool isGas)
    {
        if (!CanEditDevice || ApplyPending || (dragIndex >= 0 && dragIsGas == isGas) ||
            !(isGas ? validT : validB)) return null;
        int span = isGas ? spanT : spanB;
        if (span <= 0) return null;
        float x = (isGas ? rawTVal - zeroT : rawBVal - zeroB) / (float)span;
        float y = (isGas ? axisTVal : axisBVal) / (float)AxisMax;
        return new PointF(Math.Max(0f, Math.Min(1f, x)), Math.Max(0f, Math.Min(1f, y)));
    }

    void UpdateCurveMarkers()
    {
        UpdateCurveMarker(curveBBox, ref lastBrakeMarker, CurveMarker(false));
        UpdateCurveMarker(curveGBox, ref lastThrottleMarker, CurveMarker(true));
    }

    static void UpdateCurveMarker(PictureBox graph, ref PointF? previous, PointF? marker)
    {
        if (Nullable.Equals(previous, marker)) return;
        previous = marker;
        if (graph != null) graph.Invalidate();
    }

    void RefreshPorts()
    {
        portCombo.CancelPopup();
        string selected = portCombo.SelectedItem as string;
        portCombo.BeginUpdate();
        try
        {
            portCombo.Items.Clear();
            foreach (var p in SerialPort.GetPortNames())
                portCombo.Items.Add(p);
            if (portCombo.Items.Count > 0)
                portCombo.SelectedIndex = selected != null && portCombo.Items.Contains(selected)
                    ? portCombo.Items.IndexOf(selected) : 0;
        }
        finally { portCombo.EndUpdate(); }
    }

    void TryAutoConnect()
    {
        if (!autoConnectEnabled || connection != null || closingConnection != null || searchingPort) return;
        searchingPort = true;
        int attempt = connectionAttempt;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string pedalPort = FindPedalPort();
            PostToUi(() =>
            {
                searchingPort = false;
                if (!autoConnectEnabled || connection != null || closingConnection != null ||
                    attempt != connectionAttempt || string.IsNullOrEmpty(pedalPort)) return;
                portCombo.CancelPopup();
                if (!portCombo.Items.Contains(pedalPort)) portCombo.Items.Add(pedalPort);
                portCombo.SelectedItem = pedalPort;
                Connect(true);
            });
        });
    }

    string FindPedalPort()
    {
        try
        {
            var ports = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
            if (ports.Count == 0) return null;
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
                    if (ports.Contains(token)) return token.ToUpperInvariant();
                }
            }
        }
        catch { }
        return null;
    }

    void ToggleConnect()
    {
        ++connectionAttempt;
        if (connection != null)
        {
            autoConnectEnabled = false;
            autoConnectTimer.Stop();
            Disconnect();
        }
        else if (closingConnection == null)
            Connect();
    }

    void Connect(bool silent = false)
    {
        if (connection != null || closingConnection != null) return;
        if (portCombo.SelectedItem == null)
        {
            if (!silent) ShowMessageDialog(settingsDialog.Visible ? settingsDialog : this,
                "Подключение", "Выберите COM-порт", ButtonGlyph.Info);
            return;
        }
        var port = new SerialPort(portCombo.SelectedItem.ToString(), 115200);
        try
        {
            port.ReadTimeout = 100;
            port.WriteTimeout = 100;
            port.DtrEnable = true;
            port.RtsEnable = true;
            port.Open();
        }
        catch (Exception e)
        {
            try { port.Dispose(); }
            catch (Exception closeError) { System.Diagnostics.Debug.WriteLine(closeError); }
            statusLbl.Text = "Порт недоступен: " + portCombo.SelectedItem;
            statusLbl.ForeColor = Muted;
            if (!silent && !IsTransportInterrupted(e)) ShowCommandResult(e.Message, true);
            else System.Diagnostics.Debug.WriteLine(e);
            return;
        }
        var opened = new Connection(port);
        connection = opened;
        autoConnectEnabled = true;
        autoConnectTimer.Stop();
        var reader = new Thread(() => ReaderLoop(opened)) { IsBackground = true };
        reader.Start();
        connectBtn.Text = "Отключить";
        statusLbl.Text = "Проверка прошивки: " + port.PortName;
        statusLbl.ForeColor = Muted;
        opened.Attempts = 1;
        SendWithTimeout(opened, "GET");
    }

    void Disconnect()
    {
        Connection previous = connection;
        connection = null;
        if (previous != null)
        {
            previous.Closing = true;
            previous.ApplySince = previous.ResponseSince = null;
            previous.Followup = null;
            closingConnection = previous;
            connectBtn.Enabled = false;
        }
        CancelDrag();
        validB = validT = false;
        axisBVal = axisTVal = 0;
        SetDeviceEditing();
        connectBtn.Text = "Подключить";
        statusLbl.Text = "Отключено";
        statusLbl.ForeColor = Muted;
        ShowFirmwareVersion(null);
        ShowCommandResult("", false);
    }

    bool SendWithTimeout(Connection session, string cmd)
    {
        if (session == null || session != connection || session.Closing) return false;
        try
        {
            session.WriteLine(cmd);
            session.ResponseSince = Environment.TickCount;
            return true;
        }
        catch (Exception e)
        {
            ConnectionFailed(session, e);
            return false;
        }
    }

    static bool IsTransportInterrupted(Exception error)
    {
        return error is IOException || error is InvalidOperationException ||
               error is OperationCanceledException || error is TimeoutException;
    }

    void ConnectionFailed(Connection session, Exception error)
    {
        if (connection != session) return;
        bool unexpected = error != null && !IsTransportInterrupted(error);
        ConnectionFailed(session, unexpected ? error.Message : "", unexpected);
    }

    void ConnectionFailed(Connection session, string message, bool error = false)
    {
        if (connection != session) return;
        Disconnect();
        statusLbl.Text = autoConnectEnabled ? "Связь потеряна. Ожидание педалей…" : "Связь потеряна";
        ShowCommandResult(message, error);
    }

    void FinishReader(Connection session, Exception error)
    {
        if (connection == session) ConnectionFailed(session, error);
        if (closingConnection != session) return;
        closingConnection = null;
        connectBtn.Enabled = true;
        if (autoConnectEnabled)
        {
            autoConnectTimer.Start();
            TryAutoConnect();
        }
    }

    static bool HasElapsed(int now, int? since, int delay)
    {
        return since.HasValue && unchecked(now - since.Value) >= delay;
    }

    void ProcessConnectionTimers(Connection session, int now)
    {
        if (session == null || session != connection) return;
        if (HasElapsed(now, session.ApplySince, ApplyDelayMs))
        {
            session.ApplySince = null;
            Apply();
            UpdateCurveMarkers();
        }
        if (session != connection) return;
        if (HasElapsed(now, session.ResponseSince, ResponseTimeoutMs))
        {
            session.ResponseSince = null;
            if (session.State == LinkState.Version && session.Attempts++ < 3)
                SendWithTimeout(session, "GET");
            else
                ConnectionFailed(session, "Нет ответа от устройства");
        }
        else if (session.State == LinkState.Ready && HasElapsed(now, session.LastTelemetry, TelemetryTimeoutMs))
        {
            ConnectionFailed(session, "Нет телеметрии");
        }
    }

    void QueueApply()
    {
        if (!isLoading && CanEditDevice)
        {
            connection.ApplySince = Environment.TickCount;
            UpdateCurveMarkers();
        }
    }

    bool CanEditDevice { get { return connection != null && connection.State == LinkState.Ready; } }
    bool ApplyPending { get { return connection != null && connection.ApplySince.HasValue; } }

    // A pending reply blocks input, not the controls' visual state.
    bool DeviceControlsAvailable
    {
        get
        {
            return connection != null && (connection.State == LinkState.Ready ||
                connection.State == LinkState.Changing || connection.State == LinkState.Refreshing);
        }
    }

    void UpdateCurveResetButtons()
    {
        if (resetCurveBBtn != null)
            resetCurveBBtn.Enabled = DeviceControlsAvailable && curveBCombo.SelectedIndex == UserCurve;
        if (resetCurveGBtn != null)
            resetCurveGBtn.Enabled = DeviceControlsAvailable && curveGCombo.SelectedIndex == UserCurve;
    }

    void SetDeviceEditing()
    {
        bool available = DeviceControlsAvailable;
        connectionCheck.Confirmed = available && connection.Confirmed;
        foreach (Control control in deviceControls)
            if (control.Enabled != available) control.Enabled = available;
        UpdateCurveResetButtons();
        UpdateCurveMarkers();
    }

    bool SendChange(string command, string followup = null)
    {
        if (!CanEditDevice || dragIndex >= 0) return false;
        if (ApplyPending)
        {
            ShowCommandResult("Дождитесь применения настроек", false);
            return false;
        }
        Connection session = connection;
        session.State = LinkState.Changing;
        session.Followup = followup;
        SetDeviceEditing();
        return SendWithTimeout(session, command);
    }

    void PostToUi(Action action)
    {
        try
        {
            BeginInvoke((Action)(() => { if (!closingForm) action(); }));
        }
        catch (InvalidOperationException) { } // Closing/disposed handle.
    }

    void ReaderLoop(Connection session)
    {
        var sb = new StringBuilder();
        var chunk = new char[256];
        bool overflow = false;
        Exception failure = null;
        try
        {
            while (!session.Closing)
            {
                int count;
                try { count = session.Port.Read(chunk, 0, chunk.Length); }
                catch (TimeoutException) { continue; }
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    char c = chunk[i];
                    if (c == '\n')
                    {
                        if (!overflow && sb.Length > 0)
                        {
                            string line = sb.ToString().Trim();
                            PostToUi(() => HandleLine(session, line));
                        }
                        overflow = false;
                        sb.Length = 0;
                    }
                    else if (c != '\r' && !overflow)
                    {
                        if (sb.Length < 512) sb.Append(c);
                        else overflow = true;
                    }
                }
            }
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            try { session.Port.Dispose(); }
            catch (Exception e) { if (failure == null) failure = e; }
            PostToUi(() => FinishReader(session, failure));
        }
    }

    void HandleLine(Connection session, string line)
    {
        if (session == null || session != connection || session.Closing || session.State == LinkState.Incompatible) return;
        if (line.StartsWith("DATA ", StringComparison.Ordinal))
        {
            if (session.State != LinkState.Version && session.State != LinkState.Refreshing) return;
            bool connecting = session.State == LinkState.Version;
            var fields = ReadFields(line.Substring(5));
            string version;
            fields.TryGetValue("ver", out version);
            ShowFirmwareVersion(version);
            if (version != ProtocolVersion ||
                !ApplyTelemetry(fields, true))
            {
                session.ResponseSince = null;
                session.State = LinkState.Incompatible;
                statusLbl.Text = "Требуется прошивка " + ProtocolVersion;
                statusLbl.ForeColor = Danger;
                ShowCommandResult(version != ProtocolVersion ? "Версия: " + (version ?? "1.0 или неизвестна") :
                    "Некорректный ответ на GET", true);
                SetDeviceEditing();
                return;
            }
            session.ResponseSince = null;
            session.LastTelemetry = Environment.TickCount;
            session.State = connecting ? LinkState.Stream : LinkState.Ready;
            SetDeviceEditing();
            if (connecting)
            {
                ShowCommandResult("", false);
                SendWithTimeout(session, "STREAM ON");
            }
            return;
        }
        if (line.StartsWith("STREAM ", StringComparison.Ordinal))
        {
            if (session.State == LinkState.Ready && ApplyTelemetry(ReadFields(line.Substring(7)), false))
                session.LastTelemetry = Environment.TickCount;
            return;
        }
        bool ok = line == "OK" || line.StartsWith("OK ", StringComparison.Ordinal);
        bool error = line == "ERR" || line.StartsWith("ERR ", StringComparison.Ordinal);
        if (!ok && !error) return;
        if (session.State == LinkState.Stream)
        {
            if (error) { ConnectionFailed(session, line, true); return; }
            session.ResponseSince = null;
            session.State = LinkState.Ready;
            session.Confirmed = true;
            session.LastTelemetry = Environment.TickCount;
            statusLbl.Text = "Подключено: " + session.Port.PortName;
            statusLbl.ForeColor = Success;
            SetDeviceEditing();
        }
        else if (session.State == LinkState.Changing)
        {
            ShowCommandResult(error ? line : "", error);
            if (ok && session.Followup != null)
            {
                string followup = session.Followup;
                session.Followup = null;
                SendWithTimeout(session, followup);
            }
            else
            {
                session.Followup = null;
                session.State = LinkState.Refreshing;
                SendWithTimeout(session, "GET");
            }
        }
    }

    static Dictionary<string, string> ReadFields(string payload)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in payload.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq > 0) fields[token.Substring(0, eq)] = token.Substring(eq + 1);
        }
        return fields;
    }

    static bool TryPoints(string text, out int[] points)
    {
        points = null;
        var parts = text.Split(',');
        if (parts.Length != PointCount) return false;
        var parsed = new int[PointCount];
        for (int i = 0; i < parsed.Length; ++i)
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed[i]) ||
                parsed[i] < 0 || parsed[i] > AxisMax) return false;
        points = parsed;
        return true;
    }

    static bool TryField(Dictionary<string, string> fields, string key, int min, int max, out int value)
    {
        value = 0;
        string text;
        return fields.TryGetValue(key, out text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
            value >= min && value <= max;
    }

    struct PedalState
    {
        public int Raw, Axis, Zero, Span, Deadzone, Curve, Valid;
        public int[] Points;
    }

    static bool TryPedal(Dictionary<string, string> fields, string suffix, bool full, out PedalState pedal)
    {
        pedal = new PedalState();
        if (!TryField(fields, "raw" + suffix, -7999999, 7999999, out pedal.Raw) ||
            !TryField(fields, "ax" + suffix, 0, AxisMax, out pedal.Axis) ||
            !TryField(fields, "z" + suffix, -7999999, 7999999, out pedal.Zero) ||
            !TryField(fields, "valid" + suffix, 0, 1, out pedal.Valid) ||
            (pedal.Valid == 0 && pedal.Axis != 0)) return false;
        if (!full) return true;
        string points;
        return TryField(fields, "s" + suffix, 1000, 10000000, out pedal.Span) &&
            TryField(fields, "d" + suffix, 0, 30, out pedal.Deadzone) &&
            TryField(fields, "c" + suffix, 0, UserCurve, out pedal.Curve) &&
            fields.TryGetValue("custom" + suffix, out points) && TryPoints(points, out pedal.Points);
    }

    bool ApplyTelemetry(Dictionary<string, string> fields, bool full)
    {
        PedalState brake, throttle;
        if (!TryPedal(fields, "B", full, out brake) || !TryPedal(fields, "T", full, out throttle)) return false;
        rawBVal = brake.Raw; axisBVal = brake.Axis; zeroB = brake.Zero; validB = brake.Valid == 1;
        rawTVal = throttle.Raw; axisTVal = throttle.Axis; zeroT = throttle.Zero; validT = throttle.Valid == 1;
        if (full)
        {
            bool brakePointsChanged = !SamePoints(customB, brake.Points);
            bool throttlePointsChanged = !SamePoints(customG, throttle.Points);
            bool brakeChanged = brakePointsChanged || spanB != brake.Span ||
                dzBTrack.Value != brake.Deadzone || curveBCombo.SelectedIndex != brake.Curve;
            bool throttleChanged = throttlePointsChanged || spanT != throttle.Span ||
                dzGTrack.Value != throttle.Deadzone || curveGCombo.SelectedIndex != throttle.Curve;
            spanB = brake.Span; spanT = throttle.Span;
            if (brakePointsChanged) customB = brake.Points;
            if (throttlePointsChanged) customG = throttle.Points;
            isLoading = true;
            dzBTrack.Value = brake.Deadzone; dzGTrack.Value = throttle.Deadzone;
            curveBCombo.SelectedIndex = brake.Curve; curveGCombo.SelectedIndex = throttle.Curve;
            isLoading = false;
            SyncPresetSelection(false);
            SyncPresetSelection(true);
            if (brakeChanged) InvalidateCurve(false, brakePointsChanged);
            if (throttleChanged) InvalidateCurve(true, throttlePointsChanged);
        }
        return true;
    }

    void Apply()
    {
        int cb = curveBCombo.SelectedIndex;
        int cg = curveGCombo.SelectedIndex;
        SendChange(string.Format(CultureInfo.InvariantCulture, "SET dzB={0} dzT={1} curveB={2} curveT={3}",
            dzBTrack.Value, dzGTrack.Value, cb, cg));
    }

    void ShowCommandResult(string text, bool error)
    {
        Color color = error ? Danger : Fg;
        if (commandLbl.ForeColor != color) commandLbl.ForeColor = color;
        if (commandLbl.Text != text)
        {
            commandLbl.Text = text;
            toolTips.SetToolTip(commandLbl, string.IsNullOrEmpty(text) ? null : text);
        }
    }

    static float DeadzoneRatio(int span, int percent)
    {
        return span > 0 ? (span * percent / 100) / (float)span : percent / 100f;
    }

    void ShowFirmwareVersion(string version)
    {
        firmwareLbl.Text = "Прошивка: " + (string.IsNullOrEmpty(version) ? "—" : "v" + version);
        toolTips.SetToolTip(firmwareLbl, version);
    }

    const float CurvePointRadius = 6f;
    const float CurvePointOutline = 1.75f;
    const float CurveMarkerRadius = 7.5f;

    static readonly float GraphDpi = ReadSystemDpi();

    static float ReadSystemDpi()
    {
        using (var graphics = Graphics.FromHwnd(IntPtr.Zero))
            return graphics.DpiX;
    }

    static Rectangle PlotArea(PictureBox box)
    {
        int pointClearance = (int)Math.Ceiling(Scaled(GraphDpi, CurveMarkerRadius + 1));
        int left = TextRenderer.MeasureText("100%", box.Font).Width + pointClearance;
        int end = Math.Max(pointClearance, left / 2);
        int top = Math.Max(pointClearance, box.Font.Height / 2 + Pixels(GraphDpi, 2));
        return Rectangle.FromLTRB(left, top, box.ClientSize.Width - end,
            box.ClientSize.Height - box.Font.Height - pointClearance - Pixels(GraphDpi, 2));
    }

    static PointF CurveNode(int index, int value, float deadzone, Rectangle plot)
    {
        float x = deadzone + (1f - deadzone) * index / (PointCount - 1);
        return new PointF(plot.Left + x * plot.Width, plot.Bottom - value / (float)AxisMax * plot.Height);
    }

    void DrawCurve(Graphics g, int dzPercent, int curveType, Color color, bool isGas)
    {
        PictureBox box = isGas ? curveGBox : curveBBox;
        Rectangle plot = PlotArea(box);
        if (plot.Width <= 0 || plot.Height <= 0) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var gridPen = new Pen(GraphGrid))
        {
            for (int i = 0; i <= 4; i++)
            {
                int x = plot.Left + i * plot.Width / 4;
                int y = plot.Bottom - i * plot.Height / 4;
                g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                string tick = (i * 25).ToString(CultureInfo.InvariantCulture) + "%";
                if (i != 0)
                    TextRenderer.DrawText(g, tick, box.Font,
                        new Rectangle(0, y - box.Font.Height / 2, plot.Left - Pixels(GraphDpi, 9), box.Font.Height),
                        Fg, TextFormatFlags.Right | TextFormatFlags.NoPadding);
                int halfWidth = plot.Left / 2;
                TextRenderer.DrawText(g, tick, box.Font,
                    new Rectangle(x - halfWidth, plot.Bottom + Pixels(GraphDpi, 9), 2 * halfWidth, box.Font.Height),
                    Fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            }
        }
        using (var axisPen = new Pen(Fg, Scaled(GraphDpi, 1f)))
        {
            g.DrawLine(axisPen, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            g.DrawLine(axisPen, plot.Left, plot.Top, plot.Left, plot.Bottom);
        }

        const int steps = 100;
        float dz = DeadzoneRatio(isGas ? spanT : spanB, dzPercent);
        var pts = new PointF[curveType == UserCurve ? PointCount + 1 : steps + 1];
        int[] custom = isGas ? customG : customB;
        if (curveType == UserCurve)
        {
            for (int i = 0; i < PointCount; i++)
                pts[i + 1] = CurveNode(i, custom[i], dz, plot);
            pts[0] = new PointF(plot.Left, pts[1].Y);
        }
        else
        {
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
                pts[i] = new PointF(plot.Left + x * plot.Width, plot.Bottom - yval * plot.Height);
            }
        }

        using (var fill = new SolidBrush(Color.FromArgb(65, color)))
        {
            var poly = new PointF[pts.Length + 2];
            poly[0] = new PointF(plot.Left, plot.Bottom);
            Array.Copy(pts, 0, poly, 1, pts.Length);
            poly[poly.Length - 1] = new PointF(plot.Right, plot.Bottom);
            g.FillPolygon(fill, poly);
        }
        using (var pen = new Pen(color, Scaled(GraphDpi, 3.1f)) { LineJoin = LineJoin.Round })
            g.DrawLines(pen, pts);

        if (curveType == UserCurve)
        {
            using (var fill = new SolidBrush(color))
            using (var outline = new Pen(Fg, Scaled(GraphDpi, CurvePointOutline)))
            {
                float radius = Scaled(GraphDpi, CurvePointRadius) - outline.Width / 2;
                for (int i = 1; i < pts.Length; i++)
                {
                    float px = pts[i].X, py = pts[i].Y;
                    FillDot(g, fill, pts[i], radius);
                    g.DrawEllipse(outline, px - radius, py - radius, 2 * radius, 2 * radius);
                }
            }
        }

        PointF? marker = CurveMarker(isGas);
        if (!marker.HasValue) return;
        float mx = plot.Left + marker.Value.X * plot.Width;
        float my = plot.Bottom - marker.Value.Y * plot.Height;
        using (var guide = new Pen(Color.FromArgb(150, 255, 255, 255)) { DashStyle = DashStyle.Dash })
        {
            g.DrawLine(guide, mx, plot.Top, mx, plot.Bottom);
            g.DrawLine(guide, plot.Left, my, plot.Right, my);
        }
        float markerRadius = Scaled(GraphDpi, 6f);
        using (var fill = new SolidBrush(Fg))
            FillDot(g, fill, new PointF(mx, my), markerRadius);
        using (var markerPen = new Pen(color, Scaled(GraphDpi, 3f)))
            g.DrawEllipse(markerPen, mx - markerRadius, my - markerRadius, 2 * markerRadius, 2 * markerRadius);
    }

    void OnCurveMouseDown(MouseEventArgs e, bool isGas)
    {
        if (e.Button != MouseButtons.Left || !CanEditDevice || ApplyPending || dragIndex >= 0 ||
            (isGas ? curveGCombo.SelectedIndex : curveBCombo.SelectedIndex) != UserCurve) return;
        PictureBox box = isGas ? curveGBox : curveBBox;
        Rectangle plot = PlotArea(box);
        if (plot.Width <= 0 || plot.Height <= 0) return;
        float dz = isGas ? DeadzoneRatio(spanT, dzGTrack.Value) : DeadzoneRatio(spanB, dzBTrack.Value);
        int[] custom = isGas ? customG : customB;
        int best = -1;
        float bestDist = Scaled(GraphDpi, CurvePointRadius + 3);
        for (int i = 0; i < PointCount; i++)
        {
            PointF point = CurveNode(i, custom[i], dz, plot);
            float dx = e.X - point.X;
            float dy = e.Y - point.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        if (best >= 0)
        {
            dragIndex = best;
            dragOriginal = custom[best];
            dragStartY = e.Y;
            dragIsGas = isGas;
            box.Capture = true;
            UpdateCurveMarkers();
        }
    }

    void OnCurveMouseMove(MouseEventArgs e, bool isGas)
    {
        if (dragIndex < 0 || dragIsGas != isGas) return;
        PictureBox box = isGas ? curveGBox : curveBBox;
        Rectangle plot = PlotArea(box);
        if (plot.Height <= 0) return;
        int[] custom = isGas ? customG : customB;
        int delta = dragStartY - e.Y;
        int val;
        if (delta > 0 && e.Y <= plot.Top) val = AxisMax;
        else if (delta < 0 && e.Y >= plot.Bottom) val = 0;
        else
        {
            int increment = (int)Math.Round(delta * (double)AxisMax / plot.Height, MidpointRounding.AwayFromZero);
            val = Math.Max(0, Math.Min(AxisMax, dragOriginal + increment));
        }
        if (custom[dragIndex] == val) return;
        custom[dragIndex] = val;
        InvalidateCurve(isGas, true);
    }

    void OnCurveMouseUp(MouseEventArgs e, bool isGas)
    {
        if (e.Button != MouseButtons.Left || dragIndex < 0 || dragIsGas != isGas) return;
        int edited = dragIndex;
        dragIndex = -1;
        int[] custom = isGas ? customG : customB;
        (isGas ? curveGBox : curveBBox).Capture = false;
        if (custom[edited] != dragOriginal && !SendChange(SetCustomCommand(isGas, custom)))
        {
            custom[edited] = dragOriginal;
            InvalidateCurve(isGas, true);
        }
        UpdateCurveMarkers();
    }

    void CancelDrag()
    {
        if (dragIndex < 0) return;
        int[] points = dragIsGas ? customG : customB;
        bool changed = points[dragIndex] != dragOriginal;
        points[dragIndex] = dragOriginal;
        dragIndex = -1;
        (dragIsGas ? curveGBox : curveBBox).Capture = false;
        if (changed) InvalidateCurve(dragIsGas, true);
        UpdateCurveMarkers();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x020A && CanEditDevice && dragIndex < 0)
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
        base.OnFormClosing(e);
        if (e.Cancel) return;
        closingForm = true;
        autoConnectTimer.Stop();
        uiTimer.Stop();
        Disconnect();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            toolTips.Dispose();
            if (uiTimer != null) uiTimer.Dispose();
            if (autoConnectTimer != null) autoConnectTimer.Dispose();
            if (settingsDialog != null) settingsDialog.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            if (headerImage != null) headerImage.Dispose();
            if (appWindowIcon != null) appWindowIcon.Dispose();
        }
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
