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
using System.Runtime.InteropServices;

[assembly: AssemblyVersion(MainForm.AppVersion + ".0")]
[assembly: AssemblyFileVersion(MainForm.AppVersion + ".0")]
[assembly: AssemblyInformationalVersion(MainForm.AppVersion)]
[assembly: AssemblyTitle("Racing Pedals")]
[assembly: AssemblyProduct("Racing Pedals")]

public partial class MainForm : Form
{
    // E9.1: диагностическое логирование реального обмена с контроллером.
    // Включается переменной окружения PEDALS_DIAG=1 или файлом pedals_diag.on
    // рядом с exe. Пишет в %TEMP%\RacingPedals\exchange.log (UTC, TX/RX/EV).
    internal static class ExchangeLog
    {
        static readonly object Gate = new object();
        static bool init, enabled;
        static string path;

        static bool Enabled()
        {
            if (init) return enabled;
            init = true;
            try { enabled = Environment.GetEnvironmentVariable("PEDALS_DIAG") == "1"; }
            catch { enabled = false; }
            if (!enabled)
            {
                try
                {
                    string dir = Path.GetDirectoryName(Application.ExecutablePath);
                    if (dir != null) enabled = File.Exists(Path.Combine(dir, "pedals_diag.on"));
                }
                catch { }
            }
            if (enabled)
            {
                try
                {
                    // E14.1: в тестовом режиме лог живёт только в корне прогона.
                    string dir = testStateRoot != null
                        ? testStateRoot
                        : Path.Combine(Path.GetTempPath(), "RacingPedals");
                    Directory.CreateDirectory(dir);
                    path = Path.Combine(dir, "exchange.log");
                    File.WriteAllText(path,
                        "# Racing Pedals exchange log (UTC)\r\n" +
                        "# TX = отправлено в COM, RX = получено из COM, EV = событие приложения\r\n");
                }
                catch { enabled = false; }
            }
            return enabled;
        }

        public static void Tx(string line) { Log("TX", line); }
        public static void Rx(string line) { Log("RX", line); }
        public static void Event(string text) { Log("EV", text); }

        static void Log(string dir, string text)
        {
            if (!Enabled()) return;
            lock (Gate)
            {
                try
                {
                    File.AppendAllText(path,
                        DateTime.UtcNow.ToString("HH:mm:ss.fff") + " " + dir + " " +
                        (text ?? "").Replace("\r", " ").Replace("\n", " ") + "\r\n");
                }
                catch { }
            }
        }
    }
    const int PointCount = 9;
    const int AxisMax = 65535;
    // R5: зеркальные константы прошивки (PedalStorage::RawLimit/MinSpan/MaxSpan).
    const long RawLimitMirror = 8000000;
    const int MinSpanMirror = 1000;
    const int MaxSpanMirror = 10000000;
    const int UserCurve = 4;
    internal const string AppVersion = "2.0.0";
    // M-03: версия протокола (отдельная от версии прошивки и версии приложения).
    const string ProtocolVersion = "2.0.0";
    const int ApplyDelayMs = 400;
    const int ResponseTimeoutMs = 1000;
    const int TelemetryTimeoutMs = 2000;

    enum LinkState { Version, Stream, Ready, Changing, Refreshing, Incompatible }

    // M-04: состояние ожидающего применения пресета (не static, привязано к сессии).
    sealed class PendingPreset
    {
        public string PresetName;
        public bool IsGas;
        public int[] RequestedPoints = new int[PointCount];
        public int ExpectedCurve;
        public Connection Session;
    }

    sealed class Connection
    {
        public readonly SerialPort Port;
        public readonly Action<string> WriteLine;
        public volatile bool Closing;
        public LinkState State;
        public bool Confirmed;
        public int Attempts;
        public int FormatAttempts;  // APP-02: повторы при ошибке формата DATA
        public string Followup;
        public int? ApplySince, ResponseSince;
        public int LastTelemetry;
        public PendingPreset PendingPreset;  // M-04: ожидающее подтверждение применение пресета
        // E14.2 (§2.4): один адресный ожидающий запрос на сеанс.
        public bool HasPending;
        public string PendingOp;
        public char PendingCh;
        public uint PendingQ, PendingA;
        public uint ConfirmedAttempt;   // a принятого START/RETRY этого сеанса
        public char AttemptCh;
        public bool AttemptKindZero;    // R4: вид подтверждённой попытки (CAL0/CALMAX)
        public string LastSentCommand;  // R7: последняя проводная команда (для тестового симулятора)
        public bool RecoveryActive;     // R4: эпизод recovery (flex read-back) — heartbeat заморожен
        public int RecoveryCancelCount; // R4: авто-Cancel за эпизод (первый + один повтор)
        public bool HasPendingGet;
        public uint PendingGetQ, PendingGetA;
        public int GetAttempts;         // повторы GET в текущей последовательности (попытки, не считая первую)
        public int GetSeqCount;         // R4: общий бюджет GET на последовательность (≤3 включая первый)
        public bool CancelQueued;       // E14.2 (§2.4): Cancel отправляется после завершения уже отправленной команды
        public string CancelOp;
        public bool CancelIsGas;
        public bool ReadBackTried;      // E14.2 (§2.2 п.5): read-back GET после таймаута адресной команды уже выполнялся
        public uint ReadBackQ;
        public string ReadBackOp;       // R4: операция, чей ACK потерян (flex-правила по операциям)
        public string ReadBackCancelOp;
        public bool ReadBackIsGas;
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
    DarkProgressBar axisBBar;
    Button cal0B, calMaxB;
    RaceSlider dzBTrack;
    Label dzBValue;
    ComboBox curveBCombo;
    RaceButton[] curveBBtns;
    PictureBox curveBBox;

    // Gas (right)
    Label axisGLabel;
    DarkProgressBar axisGBar;
    Button cal0G, calMaxG;
    RaceSlider dzGTrack;
    Label dzGValue;
    ComboBox curveGCombo;
    RaceButton[] curveGBtns;
    PictureBox curveGBox;

    Button resetBtn;
    Button resetCurveBBtn, resetCurveGBtn;
    Button presetBSaveBtn, presetGSaveBtn, presetBDeleteBtn, presetGDeleteBtn;

    // E9.4: раздельные имена встроенных кривых для тормоза и газа (ID 0..4).
    static readonly string[] BrakeCurveNames = { "Линейная", "Trail Braking", "Progressive", "Threshold", "Пользовательская (9 точек)" };
    static readonly string[] GasCurveNames = { "Линейная", "Smooth Throttle", "Partial Throttle", "Progressive Gas", "Пользовательская (9 точек)" };
    static string[] CurveNames(bool isGas) { return isGas ? GasCurveNames : BrakeCurveNames; }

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
        // E9.3 (R-APP-01): хеш содержимого файла на момент загрузки и признак
        // ошибки чтения (повреждённый/нечитаемый файл не перезаписывается).
        public string Hash;
        public bool LoadFailed;
        // E14.3: причина отказа загрузки (путь остаётся в сообщении сохранения).
        public string LoadError;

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
    // E9.1: калибровочные поля
    int csVal = 0;              // 0=factory, 1=saved, 2=active
    // E9.1: наличие сохранённой калибровки (savedOk в прошивке). Обновляется
    // только в покое (cs=0/1); cs=2 (активная транзакция) не должен затирать
    // этот факт, иначе CAL_SAVE формируется в неверных координатах (ERR stale).
    bool savedCalExists;
    int szB, ssB, szT, ssT;     // сохранённые zero/span
    // E9.1: ожидаемое подтверждение CAL_SAVE (в сохранённых координатах)
    int saveExpectedZ, saveExpectedS;
    bool savePending, savePendingGas;
    // E14.2 (§2.1/§2.4/§2.6): снимок DATA и подтверждение Save по read-back.
    int savedVal, knownMask, maxKnownMask, genVal, flashVal;
    uint revVal;
    bool calApiSupported;
    int saveExpectedGen, saveBaselineMaxKnown;
    bool saveKindZero;
    // R4: COMMIT ACK как источник expected; неизменяемый baseline на Save.
    bool hasCommitExpected;
    int commitExpectedZ, commitExpectedS, commitExpectedSz, commitExpectedSs;
    bool commitExpectedGas;
    int saveBaselineGen, saveBaselineKnown, saveBaselineSavedVal;
    int saveBaselineOtherZ, saveBaselineOtherS, saveBaselineSelfZ, saveBaselineSelfS;
    // H4 (reaudit): неизменяемый baseline фиксируется на START, а не на Save.
    bool hasStartBaseline;
    bool startBaselineGas;
    int startBaselineGen, startBaselineKnown, startBaselineMaxKnown, startBaselineSavedVal;
    int startBaselineSelfZ, startBaselineSelfS, startBaselineOtherZ, startBaselineOtherS;
    uint nextQ = 1;  // монотонный q процесса; на reconnect НЕ сбрасывается
    PointF? lastBrakeMarker, lastThrottleMarker;
    System.Windows.Forms.Timer uiTimer;
    System.Windows.Forms.Timer autoConnectTimer;
    bool autoConnectEnabled = true;
    // E13.1: локальный статус «Нет сигнала» только после 1000 мс valid=0.
    Label statusBLabel, statusGLabel;
    string lastStatusB, lastStatusT;
    bool compatibleTelemetryReceived;
    int? invalidSinceB, invalidSinceT;
    // E13.1: выбранная точка пользовательской кривой для правки стрелками.
    int selectedPointB = -1, selectedPointG = -1;
    // E14.1: единственный явный корень состояния тестового прогона.
    // Задаётся до создания формы; в штатном запуске остаётся null и все
    // продуктовые пути (включая last_port.txt) не меняются.
    static string testStateRoot;
    internal static string TestStateRoot { get { return testStateRoot; } }

    static bool IsUnder(string path, string parent)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(parent)) return false;
        string a = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
               a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Маркер создаётся тестовым runner'ом. Защищает от случайного указания
    // реального профиля или каталога продукта вместо изолированного корня.
    internal static void UseTestStateRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("E14.1: test state root is not set");
        string full;
        try { full = Path.GetFullPath(root); }
        catch { throw new InvalidOperationException("E14.1: invalid test state root: " + root); }
        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string realProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RacingPedals");
        string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
        if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase) ||
            IsUnder(full, realProfile) ||
            (exeDir != null && IsUnder(full, exeDir)) ||
            !File.Exists(Path.Combine(full, ".e14_1_test_root")))
            throw new InvalidOperationException("E14.1: unsafe test state root: " + full);
        Directory.CreateDirectory(full);
        testStateRoot = full;
    }

    internal static MainForm CreateTestForm()
    {
        if (testStateRoot == null)
            throw new InvalidOperationException("E14.1: test form requires UseTestStateRoot first");
        return new MainForm();
    }

    // E9.3 APP-01: последний рабочий порт.
    static string LastPortFile
    {
        get
        {
            if (testStateRoot != null) return Path.Combine(testStateRoot, "last_port.txt");
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RacingPedals", "last_port.txt");
        }
    }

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
    // E14.3 MX (OQ-MX-5): отдельный жёлтый цвет; текст сокращён владельцем до
    // «Настройте MAX» — исходная формулировка не помещалась в ячейку 142 px.
    static readonly Color MaxCalibrationColor = HC ? Color.FromArgb(150, 100, 0) : Color.FromArgb(255, 204, 0);
    const string MaxCalibrationWarning = "Настройте MAX";
    static readonly Color Border = HC ? SystemColors.ControlDark : Color.FromArgb(64, 83, 94);
    static readonly Color ButtonBg = HC ? SystemColors.ButtonFace : Color.FromArgb(24, 39, 48);
    static readonly Color ButtonHover = HC ? SystemColors.ButtonHighlight : Color.FromArgb(43, 62, 73);
    static readonly Color GraphBg = HC ? SystemColors.Window : Color.FromArgb(4, 11, 16);
    static readonly Color GraphGrid = HC ? SystemColors.ControlDark : Color.FromArgb(28, 40, 47);
    // E9.4: короткие подписи кнопок (раздельно для педалей).
    static readonly string[] BrakeCurveTitles = { "Линейная", "Trail", "Progressive", "Threshold", "Пользовательская" };
    static readonly string[] GasCurveTitles = { "Линейная", "Smooth", "Partial", "Progressive", "Пользовательская" };
    static string[] CurveTitlesFor(bool isGas) { return isGas ? GasCurveTitles : BrakeCurveTitles; }
    static readonly int[] CurveTileOrder = { 0, 2, 1, 3, 4 };

    // E9.4: утверждённые 9-точечные массивы встроенных пресетов (ID 1..3).
    static readonly int[] BrakeTrail = { 0, 1602, 6086, 14094, 22422, 32031, 42281, 53172, 65535 };
    static readonly int[] BrakeProgressive = { 0, 4485, 10571, 17617, 25945, 35234, 44844, 55093, 65535 };
    static readonly int[] BrakeThreshold = { 0, 12813, 24344, 34594, 43562, 51250, 57015, 61500, 65535 };
    static readonly int[] GasSmooth = { 0, 5766, 14735, 26906, 38437, 48687, 56375, 61500, 65535 };
    static readonly int[] GasPartial = { 0, 9610, 19860, 29469, 36516, 41320, 46445, 56695, 65535 };
    static readonly int[] GasProgressive = { 0, 2563, 7047, 13453, 21781, 32031, 43562, 54453, 65535 };
    static int[] PresetPoints(bool isGas, int id)
    {
        if (!isGas)
        {
            if (id == 1) return BrakeTrail;
            if (id == 2) return BrakeProgressive;
            if (id == 3) return BrakeThreshold;
        }
        else
        {
            if (id == 1) return GasSmooth;
            if (id == 2) return GasPartial;
            if (id == 3) return GasProgressive;
        }
        return null;
    }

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
        bool nine = points != null;   // E9.4: пресеты (ID 1..3) и Custom — 9 узлов
        var nodes = new PointF[nine ? PointCount : 25];
        for (int i = 0; i < nodes.Length; i++)
        {
            float x = i / (float)(nodes.Length - 1);
            float y = nine ? points[i] / (float)AxisMax : CurveShape(x, type);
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
        public GraphitePanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.DoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            PaintSurface(e.Graphics, ClientRectangle);
        }
    }

    sealed class PedalCard : Panel
    {
        Bitmap background;
        float backgroundDpi;
        Color accentColor;

        public Color AccentColor
        {
            get { return accentColor; }
            set
            {
                if (accentColor == value) return;
                accentColor = value;
                InvalidateBackground();
            }
        }

        public PedalCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientSize.Width < 3 || ClientSize.Height < 3)
            {
                base.OnPaintBackground(e);
                return;
            }
            float dpi = e.Graphics.DpiX;
            if (background == null || background.Size != ClientSize || backgroundDpi != dpi)
            {
                var replacement = CreatePedalBackground(ClientSize, dpi, AccentColor, BackColor, SystemInformation.HighContrast);
                ReleaseBackground();
                background = replacement;
                backgroundDpi = dpi;
            }
            // Transparent children paint into a translated graphics context. Keep that
            // origin and its clip; the cached bitmap is always in physical pixels.
            e.Graphics.DrawImage(background, ClientRectangle, 0, 0,
                background.Width, background.Height, GraphicsUnit.Pixel);
        }

        protected override void OnBackColorChanged(EventArgs e)
        {
            InvalidateBackground();
            base.OnBackColorChanged(e);
        }

        protected override void OnSystemColorsChanged(EventArgs e)
        {
            InvalidateBackground();
            base.OnSystemColorsChanged(e);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x031A) InvalidateBackground(); // WM_THEMECHANGED
        }

        void InvalidateBackground()
        {
            ReleaseBackground();
            Invalidate(true);
        }

        void ReleaseBackground()
        {
            if (background == null) return;
            background.Dispose();
            background = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleaseBackground();
            base.Dispose(disposing);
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
                int plotHeight = r.Height / 2;
                if (caption.IndexOf('\n') >= 0)
                    plotHeight = Math.Min(plotHeight, Math.Max(1, r.Height - 2 * Font.Height - Pixels(g.DpiX, 6)));
                int plotWidth = Math.Min(r.Width - 6, Pixels(g.DpiX, 56));
                DrawMiniCurve(g, new Rectangle((r.Width - plotWidth) / 2, 2, plotWidth, plotHeight),
                    CurveIndex, CurvePoints == null ? null : CurvePoints(), text);
                r.Y += plotHeight;
                r.Height -= plotHeight;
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

    sealed class PedalViewport : Panel
    {
        readonly TableLayoutPanel pedals;

        public PedalViewport(TableLayoutPanel pedals)
        {
            this.pedals = pedals;
            Controls.Add(pedals);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            // WinForms determines which scrollbars to show in base.OnLayout.
            // Give it bounds for this viewport, not the previous window size.
            if (pedals != null) FitPedalColumns(this, pedals);
            base.OnLayout(e);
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
            // The chart sits inside the card's content inset. Use the same tone
            // as the card at rest so the label area merges into the surface.
            using (var background = new SolidBrush(PedalSurface))
                g.FillRectangle(background, e.ClipRectangle);
        }
    }

    // E13.1: keeps the actual PlotArea close to 3:1 independently of window size and DPI.
    sealed class GraphHost : Panel
    {
        readonly PictureBox box;

        public GraphHost(PictureBox child)
        {
            box = child;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Controls.Add(box);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            LayoutBox();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutBox();
        }

        void LayoutBox()
        {
            if (box == null || ClientSize.Width < 80) return;
            Padding m = MainForm.PlotMargins(box);
            int plotWidth = ClientSize.Width - m.Left - m.Right;
            if (plotWidth < 80) return;
            int height = plotWidth / 3 + m.Top + m.Bottom;
            int width = ClientSize.Width;
            if (height > ClientSize.Height)
            {
                height = ClientSize.Height;
                plotWidth = Math.Max(80, (height - m.Top - m.Bottom) * 3);
                width = Math.Min(ClientSize.Width, plotWidth + m.Left + m.Right);
            }
            int top = Math.Max(0, (ClientSize.Height - height) / 2);
            int left = Math.Max(0, (ClientSize.Width - width) / 2);
            box.SetBounds(left, top, width, height);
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
                int w = (int)Math.Round(Value / (double)AxisMax * r.Width);
                if (w == 0) return;
                var state = g.Save();
                try
                {
                    g.SetClip(path, CombineMode.Intersect);
                    var bar = new Rectangle(0, 0, w, r.Height);
                    using (var fillPath = RoundedRect(bar, Math.Min(w, r.Height) / 2))
                    using (var br = new LinearGradientBrush(bar, fill,
                        HC ? fill : fill == Brake ? RedShade(201) : ControlPaint.Dark(fill, .18f), 90f))
                        g.FillPath(br, fillPath);
                }
                finally { g.Restore(state); }
            }
        }
    }

    public MainForm()
    {
        FormBorderStyle = FormBorderStyle.Sizable;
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
        // E13.1: keep the physical window inside the working area at 100/125/150% DPI.
        float dpiScale = GraphDpi / 96f;
        Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
        int startW = Math.Max(900, Math.Min(1400, (int)(workArea.Width / dpiScale)));
        int startH = Math.Max(560, Math.Min(800, (int)(workArea.Height / dpiScale)));
        Size = new Size(startW, startH);
        MinimumSize = new Size(Math.Min(1120, (int)(workArea.Width / dpiScale)), Math.Min(700, (int)(workArea.Height / dpiScale)));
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
            Padding = new Padding(10, 4, 10, 10),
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
        var pedals = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent,
            Margin = Padding.Empty, MinimumSize = new Size(0, 498) };
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        pedals.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        pedals.Controls.Add(MakePedalPanel("ТОРМОЗ", false), 0, 0);
        pedals.Controls.Add(MakePedalPanel("ГАЗ", true), 1, 0);
        var viewport = new PedalViewport(pedals)
        {
            Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0, 7, 0, 7), BackColor = Bg
        };
        root.Controls.Add(viewport, 0, 1);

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
        Load += (s, e) =>
        {
            Rectangle work = Screen.FromControl(this).WorkingArea;
            var minimum = new Size(Math.Min(MinimumSize.Width, work.Width), Math.Min(MinimumSize.Height, work.Height));
            if (MinimumSize != minimum) MinimumSize = minimum;
            var size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
            if (Size != size) Size = size;
            var location = new Point(Math.Max(work.Left, Math.Min(Left, work.Right - Width)),
                                     Math.Max(work.Top, Math.Min(Top, work.Bottom - Height)));
            if (Location != location) Location = location;
        };
        Shown += (s, e) =>
        {
            uiTimer.Start();
            autoConnectTimer.Start();
            statusLbl.Text = "Ожидание педалей…";
            statusLbl.ForeColor = Muted;
            TryAutoConnect();
        };
    }

    Panel MakePedalPanel(string title, bool isGas)
    {
        var p = new PedalCard
        {
            Dock = DockStyle.Fill,
            BackColor = Bg,
            Padding = new Padding(27, 14, 22, 19),
            Margin = Padding.Empty,
            AccentColor = isGas ? Gas : Brake
        };

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.Transparent, Padding = new Padding(0), Margin = new Padding(0) };
        p.Controls.Add(t);
        const int titleHeight = 66, axisHeight = 34, calibrationHeight = 76, selectorHeight = 78, presetHeight = 44;
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, titleHeight)); // title + local sensor status
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, axisHeight)); // axis scale
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, calibrationHeight)); // calibration and dead zone
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, selectorHeight)); // mode selection
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100F)); // graph
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, presetHeight)); // presets

        Color pedalColor = isGas ? Gas : Brake;
        var titleRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1,
            BackColor = Color.Transparent, Margin = Padding.Empty };
        titleRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 142));
        titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
        var pedalMark = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
        pedalMark.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int size = Pixels(e.Graphics.DpiX, 34);
            DrawButtonGlyph(e.Graphics, 0, (pedalMark.Height - size) / 2 - 2, size, pedalColor, ButtonGlyph.Pedal);
        };
        titleRow.Controls.Add(pedalMark, 0, 0);
        var titleLbl = new Label
        {
            Text = title,
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 23F, FontStyle.Bold),
            ForeColor = Fg,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        titleRow.Controls.Add(titleLbl, 1, 0);
        // E13.1: локальный статус занимает фиксированную ячейку; пустой текст не меняет компоновку.
        var statusLabel = new Label { Dock = DockStyle.Fill, ForeColor = Danger, BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleCenter, Margin = Padding.Empty, Text = "",
            Font = new Font("Segoe UI", 12F, FontStyle.Bold), AutoEllipsis = true };
        if (isGas) statusGLabel = statusLabel; else statusBLabel = statusLabel;
        titleRow.Controls.Add(statusLabel, 2, 0);
        var axisValue = new AxisPercentLabel { Text = "0%", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Segoe UI", 34F, FontStyle.Bold), ForeColor = pedalColor, BackColor = Color.Transparent,
            AccessibleName = title + " — AXIS", Margin = Padding.Empty };
        if (isGas) axisGLabel = axisValue; else axisBLabel = axisValue;
        titleRow.Controls.Add(axisValue, 3, 0);
        t.Controls.Add(titleRow, 0, 0);

        var axisRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent, Margin = Padding.Empty };
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        axisRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var axisCap = new Label { Text = "AXIS:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = pedalColor, BackColor = Color.Transparent, Margin = Padding.Empty,
            Font = new Font("Segoe UI", 12F, FontStyle.Bold) };
        axisRow.Controls.Add(axisCap, 0, 0);
        var axisBar = new DarkProgressBar(pedalColor) { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6),
            AccessibleName = title + " — шкала AXIS" };
        if (isGas) axisGBar = axisBar; else axisBBar = axisBar;
        axisRow.Controls.Add(axisBar, 1, 0);
        t.Controls.Add(axisRow, 0, 1);

        var calibration = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2,
            BackColor = Color.Transparent, Margin = new Padding(0, 5, 0, 4) };
        calibration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        calibration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        calibration.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        calibration.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        calibration.Controls.Add(MakeLabel("Калибровка"), 0, 0);
        t.Controls.Add(calibration, 0, 2);
        var calRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            BackColor = Color.Transparent, Margin = new Padding(0, 0, 7, 0) };
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43F));
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57F));
        calRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        Button b0, b1;
        if (isGas)
        {
            cal0G = MakeButton("Ноль", false, ButtonGlyph.Crosshair);
            cal0G.Dock = DockStyle.Fill;
            cal0G.Margin = new Padding(0, 1, 2, 1);
            cal0G.Click += (s, e) => ShowCalibrateZeroDialog(true);
            calMaxG = MakeButton("Максимум", false, ButtonGlyph.Gauge);
            calMaxG.Dock = DockStyle.Fill;
            calMaxG.Margin = new Padding(2, 1, 0, 1);
            calMaxG.Click += (s, e) => ShowCalibrateMaxDialog(true);
            b0 = cal0G; b1 = calMaxG;
        }
        else
        {
            cal0B = MakeButton("Ноль", false, ButtonGlyph.Crosshair);
            cal0B.Dock = DockStyle.Fill;
            cal0B.Margin = new Padding(0, 1, 2, 1);
            cal0B.Click += (s, e) => ShowCalibrateZeroDialog(false);
            calMaxB = MakeButton("Максимум", false, ButtonGlyph.Gauge);
            calMaxB.Dock = DockStyle.Fill;
            calMaxB.Margin = new Padding(2, 1, 0, 1);
            calMaxB.Click += (s, e) => ShowCalibrateMaxDialog(false);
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
        var names = CurveNames(isGas);
        var titles = CurveTitlesFor(isGas);
        curveCombo.Items.AddRange(names);
        curveCombo.SelectedIndex = 0;

        var curveBtns = new RaceButton[titles.Length];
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
                Font = new Font("Segoe UI", 10F),
                Text = titles[idx],
                AccessibleName = title + " — " + names[idx],
                Selected = idx == 0,
                SelectionColor = pedalColor,
                CurveIndex = idx,
                CurvePoints = idx == UserCurve ? (Func<int[]>)(() => isGas ? customG : customB)
                              : (idx >= 1 && idx <= 3 ? (Func<int[]>)(() => PresetPoints(isGas, idx)) : null)
            };
            toolTips.SetToolTip(b, names[idx]);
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
            UpdatePresetControls();
            if (!isLoading)
            {
                QueueApply();
                UpdateCurveResetButtons();
                InvalidateCurve(isGas, false);
            }
        };
        t.Controls.Add(selector, 0, 3);

        GraphBox box = new GraphBox { Dock = DockStyle.Fill,
            MinimumSize = new Size(100, 80), Cursor = Cursors.Hand, Margin = Padding.Empty, TabStop = true };
        box.Resize += (s, e) => box.Invalidate();
        box.MouseCaptureChanged += (s, e) => { if (!box.Capture && dragIsGas == isGas) CancelDrag(); };
        if (isGas)
        {
            curveGBox = box;
            box.Paint += (s, e) => DrawCurve(e.Graphics, dzGTrack.Value, curveGCombo.SelectedIndex, Gas, true);
            box.MouseDown += (s, e) => OnCurveMouseDown(e, true);
            box.MouseMove += (s, e) => OnCurveMouseMove(e, true);
            box.MouseUp += (s, e) => OnCurveMouseUp(e, true);
            box.KeyDown += (s, e) => OnCurveKeyDown(e, true);
        }
        else
        {
            curveBBox = box;
            box.Paint += (s, e) => DrawCurve(e.Graphics, dzBTrack.Value, curveBCombo.SelectedIndex, Brake, false);
            box.MouseDown += (s, e) => OnCurveMouseDown(e, false);
            box.MouseMove += (s, e) => OnCurveMouseMove(e, false);
            box.MouseUp += (s, e) => OnCurveMouseUp(e, false);
            box.KeyDown += (s, e) => OnCurveKeyDown(e, false);
        }
        t.Controls.Add(new GraphHost(box) { Dock = DockStyle.Fill, Margin = Padding.Empty }, 0, 4);
        // E14.3 (отдельно согласовано владельцем): блоки пресетов — по вертикальному
        // центру свободного пространства под графиками (верхний и нижний отступы
        // примерно равны). Базовый масштаб захватывается один раз до динамического
        // изменения высоты строки пресетов, иначе scale вычислялся бы от новой высоты.
        float presetLayoutScale = 0;
        TableLayoutPanel presetRow = null;
        t.Layout += (s, e) =>
        {
            // Preserve plot width on a short, wide screen. On taller screens
            // distribute some of the space left by the fixed plot aspect ratio.
            // Update the styles before the table measures its rows.
            float scale = presetLayoutScale;
            if (scale <= 0)
            {
                scale = t.RowStyles[5].Height / (float)presetHeight;
                if (scale <= 0) scale = 1;
                presetLayoutScale = scale;
            }
            Padding plotMargins = PlotMargins(box);
            int graphHeight = Math.Max(0, t.ClientSize.Width - plotMargins.Horizontal) / 3 + plotMargins.Vertical;
            float free = t.ClientSize.Height - graphHeight -
                (titleHeight + axisHeight + calibrationHeight + selectorHeight + presetHeight) * scale;
            int compact = Math.Min((int)Math.Round(8 * scale), Math.Max(0, (int)Math.Ceiling(-free / 3)));
            int extra = Math.Max(0, (int)Math.Min(free / 8, (t.ClientSize.Height - 590 * scale) / 9));
            int titleRowHeight = (int)Math.Round(titleHeight * scale) + extra - compact;
            int calibrationRowHeight = (int)Math.Round(calibrationHeight * scale) + extra - compact;
            int selectorRowHeight = (int)Math.Round(selectorHeight * scale) + 2 * extra - compact;
            if (t.RowStyles[0].Height != titleRowHeight) t.RowStyles[0].Height = titleRowHeight;
            if (t.RowStyles[2].Height != calibrationRowHeight) t.RowStyles[2].Height = calibrationRowHeight;
            if (t.RowStyles[3].Height != selectorRowHeight) t.RowStyles[3].Height = selectorRowHeight;
            if (presetRow != null)
            {
                // Центрировать блок пресетов в свободном пространстве под графиком:
                // верхний отступ (график→блок) ≈ нижний (блок→низ карточки с её
                // нижним padding 19*scale). График при этом центрируется как прежде
                // (его высота/ширина не меняются), высота presetRow и элементов —
                // прежние (36*scale): подъём строки целиком уходит в нижний margin.
                // Формула: bottomFree - lift/2 + 8*scale = lift + 19*scale,
                // откуда lift = (2/3)*(bottomFree - 11*scale). При компактной
                // высоте (lift<=0) сохраняется прежняя компоновка без подъёма.
                int axisRowHeight = (int)Math.Round(axisHeight * scale);
                int basePresetRowHeight = (int)Math.Round(presetHeight * scale);
                int graphRowBase = t.ClientSize.Height - titleRowHeight - axisRowHeight -
                    calibrationRowHeight - selectorRowHeight - basePresetRowHeight;
                int totalFree = graphRowBase - graphHeight;
                int bottomFree = totalFree > 0 ? totalFree - totalFree / 2 : 0;
                int lift = (int)Math.Round(2.0 / 3.0 * (bottomFree - 11.0 * scale));
                int presetTotalHeight;
                Padding presetMargin;
                if (lift > 0)
                {
                    presetTotalHeight = basePresetRowHeight + lift;
                    presetMargin = new Padding(0, (int)Math.Round(8 * scale), 0, lift);
                }
                else
                {
                    presetTotalHeight = basePresetRowHeight;
                    presetMargin = new Padding(0, (int)Math.Round(8 * scale), 0, 0);
                }
                if (t.RowStyles[5].Height != presetTotalHeight) t.RowStyles[5].Height = presetTotalHeight;
                if (presetRow.Margin != presetMargin) presetRow.Margin = presetMargin;
            }
        };

        // ---- preset row (under the graph): choose / save / delete custom curves ----
        presetRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 8, 0, 0)
        };
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        presetRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var presetCombo = new RaceComboBox
        {
            Dock = DockStyle.Fill,
            PresetField = true,
            FormattingEnabled = true,
            Font = new Font("Segoe UI", 10F),
            Margin = new Padding(0, 0, 4, 0),
            AccessibleName = title + " — пресеты кривых"
        };
        presetRow.SizeChanged += (s, e) => presetCombo.FitPresetField(presetRow.ClientSize.Height);
        // The native combo can preserve pixels from its previous width.
        // Repaint its complete frame when the parent assigns a new size.
        presetCombo.Resize += (s, e) => presetCombo.Invalidate();

        var savePresetBtn = MakeButton("Сохранить", false, ButtonGlyph.Save);
        savePresetBtn.AutoSize = false;
        savePresetBtn.Size = new Size(114, 36);
        savePresetBtn.Margin = new Padding(0, 0, 4, 0);
        savePresetBtn.AccessibleName = title + " — сохранить пресет";
        savePresetBtn.Click += (s, e) => SaveCurrentAsPreset(isGas, suggested =>
            PromptText("Новый пресет", "Название пресета:", suggested), ConfirmPresetOverwrite);
        deviceControls.Add(presetCombo);
        deviceControls.Add(savePresetBtn);
        if (isGas) presetGSaveBtn = savePresetBtn; else presetBSaveBtn = savePresetBtn;

        var delPresetBtn = MakeButton("", false, ButtonGlyph.Trash);
        delPresetBtn.AutoSize = false;
        delPresetBtn.Size = new Size(36, 36);
        delPresetBtn.Margin = new Padding(0, 0, 4, 0);
        delPresetBtn.AccessibleName = title + " — удалить пресет";
        toolTips.SetToolTip(delPresetBtn, "Удалить пресет");
        delPresetBtn.Click += (s, e) => DeleteSelectedPreset(presetCombo, isGas, ConfirmPresetDeletion);
        if (isGas) presetGDeleteBtn = delPresetBtn; else presetBDeleteBtn = delPresetBtn;

        var resetCurveBtn = MakeButton("Сброс кривой", false, ButtonGlyph.Reset);
        resetCurveBtn.Size = new Size(144, 36);
        resetCurveBtn.Margin = Padding.Empty;
        resetCurveBtn.AccessibleName = title + " — сброс кривой";
        resetCurveBtn.Click += (s, e) => ResetCustomCurve(isGas);
        if (isGas) resetCurveGBtn = resetCurveBtn; else resetCurveBBtn = resetCurveBtn;

        presetRow.Controls.Add(presetCombo, 0, 0);
        presetRow.Controls.Add(savePresetBtn, 1, 0);
        presetRow.Controls.Add(delPresetBtn, 2, 0);
        presetRow.Controls.Add(resetCurveBtn, 3, 0);
        t.Controls.Add(presetRow, 0, 5);

        if (isGas) presetGCombo = presetCombo; else presetBCombo = presetCombo;
        int previousPresetIndex = -1;
        presetCombo.SelectedIndexChanged += (s, e) =>
        {
            if (!presetsLoading && (!CanEditDevice || curveCombo.SelectedIndex != UserCurve))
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

        return p;
    }

    // ================= пресеты кастомных кривых =================

    PresetStore GetPresetStore(bool isGas)
    {
        return isGas ? throttlePresets : brakePresets;
    }

    static string PresetFile(PresetStore store)
    {
        if (store.Path != null)
        {
            // E14.1: в тестовом режиме запрещены пути вне корня прогона.
            if (testStateRoot != null && !IsUnder(store.Path, testStateRoot))
                throw new InvalidOperationException("E14.1: preset path outside test state root: " + store.Path);
            return store.Path;
        }
        if (testStateRoot != null) { store.Path = Path.Combine(testStateRoot, store.FileName); return store.Path; }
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

    // E14.3: отказ загрузки — файл целиком не используется, причина сохраняется
    // для сообщения при попытке сохранения (путь добавляет вызывающий код).
    static void FailPresetLoad(PresetStore store, string hash, string error)
    {
        store.Items = new List<CurvePreset>();
        store.Selected = "";
        store.Hash = hash;
        store.LoadFailed = true;
        store.LoadError = error;
    }

    // E14.3: одна копия байт на загрузку/снимок. Отсутствие файла — false,
    // прочие ошибки чтения пробрасываются вызывающему (не трактуются как пусто).
    static bool TryReadPresetBytes(string path, out byte[] bytes)
    {
        try { bytes = File.ReadAllBytes(path); return true; }
        catch (FileNotFoundException) { bytes = null; return false; }
        catch (DirectoryNotFoundException) { bytes = null; return false; }
    }

    static bool PresetSnapshotMatches(string expectedHash, bool exists, byte[] bytes)
    {
        if (expectedHash == null) return !exists;
        return exists && bytes != null && HashBytes(bytes) == expectedHash;
    }

    void LoadPresets(PresetStore store)
    {
        string path = null;
        try
        {
            path = PresetFile(store);
            byte[] bytes;
            if (!TryReadPresetBytes(path, out bytes))
            {
                store.Items = new List<CurvePreset>();
                store.Selected = "";
                store.Hash = null;
                store.LoadFailed = false;
                store.LoadError = null;
                return;
            }
            // E14.3 (исключение TOCTOU): парсинг и HashBytes — по одной копии байт.
            string hash = HashBytes(bytes);
            // E10.2: пустой файл (создан при первом запуске) — это «нет
            // пресетов», а не несовместимый формат; разрешаем первое сохранение.
            if (bytes.Length == 0)
            {
                store.Items = new List<CurvePreset>();
                store.Selected = "";
                store.Hash = hash;
                store.LoadFailed = false;
                store.LoadError = null;
                return;
            }
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (Exception ex)
            {
                FailPresetLoad(store, hash, "Файл не является корректным UTF-8: " + ex.Message);
                return;
            }
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            var items = new List<CurvePreset>();
            string selected = "";
            string error = null;
            bool sawAxmax = false, sawSelected = false;
            using (var reader = new StringReader(text))
            {
                string raw;
                while (error == null && (raw = reader.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    const string selection = "# selected=";
                    if (line.StartsWith(selection, StringComparison.Ordinal))
                    {
                        if (sawSelected) { error = "Дублирующая строка # selected="; break; }
                        sawSelected = true;
                        selected = line.Substring(selection.Length).Trim();
                        if (selected.IndexOf('|') >= 0) error = "Некорректный выбранный пресет в строке # selected=";
                        continue;
                    }
                    // E10: маркер формата файла кривых обязателен для непустого
                    // текущего формата; без него файл несовместим (legacy не мигрируется).
                    if (line.StartsWith("# axmax=", StringComparison.Ordinal))
                    {
                        if (sawAxmax) { error = "Дублирующая строка # axmax="; break; }
                        sawAxmax = true;
                        string v = line.Substring(8).Trim();
                        int ax;
                        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out ax) || ax != AxisMax)
                            error = "Несовместимый маркер формата (ожидается # axmax=" + AxisMax + ")";
                        continue;
                    }
                    int bar = line.IndexOf('|');
                    // Заголовок-комментарий писателя не содержит '|'; имя пресета
                    // может начинаться с '#' (существующий формат/тесты) — его ведём по '|'.
                    if (bar < 0 && line.StartsWith("#", StringComparison.Ordinal)) continue;
                    if (bar <= 0) { error = "Повреждённая строка пресета: " + line; break; }
                    string name = line.Substring(0, bar).Trim();
                    int[] pts;
                    if (name.Length == 0 || !TryPoints(line.Substring(bar + 1), out pts))
                    {
                        error = "Повреждённая строка пресета: " + line;
                        break;
                    }
                    if (items.Exists(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = "Неоднозначное имя пресета: " + name;
                        break;
                    }
                    items.Add(new CurvePreset { Name = name, P = pts });
                }
            }
            if (error == null && !sawAxmax)
                error = "Отсутствует маркер # axmax=" + AxisMax;
            if (error != null)
            {
                FailPresetLoad(store, hash, error);
                return;
            }
            store.Items = items;
            store.Selected = selected;
            store.Hash = hash;
            store.LoadFailed = false;
            store.LoadError = null;
        }
        catch (Exception ex)
        {
            // E9.3 (R-APP-01): повреждённый/нечитаемый файл не перезаписывается;
            // сообщение показывается при попытке сохранения.
            FailPresetLoad(store, null, (path != null ? path + ": " : "") + ex.Message);
        }
    }

    // E9.3 (R-APP-01): стабильный хеш содержимого (FNV-1a 64) для обнаружения
    // изменения файла. Не криптографический, достаточно для change-detection.
    static string HashBytes(byte[] data)
    {
        unchecked
        {
            ulong h = 1469598103934665603UL;
            foreach (byte b in data) { h ^= b; h *= 1099511628211UL; }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }
    }

    static string HashFile(string path)
    {
        try { return File.Exists(path) ? HashBytes(File.ReadAllBytes(path)) : null; }
        catch { return null; }
    }

    // E14.3: ключ mutex — нормализованный полный путь цели (не имя файла):
    // разные каталоги с одинаковым именем файла не сериализуются ложно вместе,
    // а один и тот же файл через разные относительные/регистровые записи — да.
    // Хеш короткого ключа избегает недопустимых в имени mutex символов и длины.
    static string PresetMutexName(string path)
    {
        string full = path;
        try { full = Path.GetFullPath(path); }
        catch { }
        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        return "RacingPedals.Presets." +
            HashBytes(new UTF8Encoding(false).GetBytes(full));
    }

    bool SavePresetsToDisk(PresetStore store, List<CurvePreset> items, string selected)
    {
        // E14.3: mutex сериализует экземпляры приложения вокруг проверки снимка
        // и атомарной замены; модальный диалог показывается только после
        // освобождения mutex. Ошибка создания mutex — отказ, а не запись без
        // блокировки. Гонка с произвольным внешним редактором ФС mutex не
        // решает: снимок перепроверяется максимально близко к Replace/Move.
        string path = null;
        string temporary = null;
        string dialogText = null;
        bool conflict = false;
        bool succeeded = false;
        Mutex mutex = null;
        bool acquired = false;
        try
        {
            path = PresetFile(store);
            try { mutex = new Mutex(false, PresetMutexName(path)); }
            catch (Exception ex)
            {
                dialogText = "Не удалось получить блокировку файла пресетов:\n" + path + "\n" + ex.Message +
                    "\nСохранение отменено, файл не перезаписан.";
            }
            if (mutex != null && dialogText == null)
            {
                try { acquired = mutex.WaitOne(2000); }
                catch (AbandonedMutexException) { acquired = true; }
                catch (Exception ex)
                {
                    dialogText = "Не удалось получить блокировку файла пресетов:\n" + path + "\n" + ex.Message +
                        "\nСохранение отменено, файл не перезаписан.";
                }
                if (dialogText == null && !acquired)
                    dialogText = "Файл пресетов занят другим экземпляром приложения. Сохранение отменено.";
            }
            if (mutex != null && acquired)
            {
                try
                {
                    if (store.LoadFailed)
                    {
                        dialogText = "Файл пресетов повреждён, недоступен или имеет несовместимый формат (ожидается axmax=" + AxisMax + "):\n" +
                            path + "\nПричина: " + (store.LoadError ?? "неизвестна") +
                            ".\nСохранение отменено, файл не перезаписан.";
                    }
                    else
                    {
                        byte[] currentBytes;
                        bool exists;
                        try { exists = TryReadPresetBytes(path, out currentBytes); }
                        catch (Exception ex)
                        {
                            dialogText = "Не удалось проверить актуальное содержимое файла пресетов:\n" + path + "\n" + ex.Message +
                                "\nСохранение отменено, файл не перезаписан.";
                            currentBytes = null;
                            exists = false;
                        }
                        if (dialogText == null && !PresetSnapshotMatches(store.Hash, exists, currentBytes))
                        {
                            conflict = true;
                            dialogText = "Файл пресетов изменён другим процессом. Изменения перечитаны; повторите сохранение.";
                        }
                        if (dialogText == null)
                        {
                            // Отдельный временный файл рядом с целевым.
                            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            var lines = new List<string>();
                            lines.Add("# Racing Pedals — пресеты кастомных кривых (9 точек, 0..65535)");
                            lines.Add("# axmax=65535");
                            lines.Add("# selected=" + selected);
                            foreach (var p in items)
                                lines.Add(p.Name + "|" + string.Join(",", Array.ConvertAll(p.P, x => x.ToString())));
                            File.WriteAllLines(temporary, lines.ToArray(), new UTF8Encoding(false));
                            byte[] writtenBytes = File.ReadAllBytes(temporary);
                            // Повторная сверка снимка максимально близко к замене.
                            byte[] beforeBytes;
                            bool beforeExists;
                            try { beforeExists = TryReadPresetBytes(path, out beforeBytes); }
                            catch (Exception ex)
                            {
                                dialogText = "Не удалось проверить актуальное содержимое файла пресетов:\n" + path + "\n" + ex.Message +
                                    "\nСохранение отменено, файл не перезаписан.";
                                beforeBytes = null;
                                beforeExists = false;
                            }
                            if (dialogText == null && !PresetSnapshotMatches(store.Hash, beforeExists, beforeBytes))
                            {
                                conflict = true;
                                dialogText = "Файл пресетов изменён другим процессом. Изменения перечитаны; повторите сохранение.";
                            }
                            if (dialogText == null)
                            {
                                if (beforeExists) File.Replace(temporary, path, null);
                                else File.Move(temporary, path);
                                temporary = null;
                                // Модель UI меняется только после успешной замены.
                                store.Items = items;
                                store.Selected = selected;
                                store.Hash = HashBytes(writtenBytes);
                                store.LoadFailed = false;
                                store.LoadError = null;
                                succeeded = true;
                            }
                        }
                    }
                }
                finally
                {
                    if (temporary != null)
                    {
                        try { if (File.Exists(temporary)) File.Delete(temporary); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        temporary = null;
                    }
                    try { mutex.ReleaseMutex(); } catch { }
                    acquired = false;
                }
            }
        }
        catch (Exception ex)
        {
            succeeded = false;
            dialogText = "Не удалось сохранить пресеты:\n" + (path != null ? path + "\n" : "") + ex.Message;
        }
        finally
        {
            if (temporary != null)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (mutex != null)
            {
                if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
                try { mutex.Dispose(); } catch { }
            }
        }
        if (conflict)
        {
            LoadPresets(store);
            var combo = (store == brakePresets) ? presetBCombo : presetGCombo;
            FillPresetCombo(combo, store == brakePresets);
        }
        if (dialogText != null && !succeeded)
            ShowMessageDialog(this, "Пресеты", dialogText, ButtonGlyph.Warning);
        return succeeded;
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

    static void FitPedalColumns(Panel viewport, TableLayoutPanel pedals)
    {
        int height = pedals.MinimumSize.Height;
        int width = viewport.Width;
        if (viewport.Height < height)
            width -= SystemInformation.VerticalScrollBarWidth;
        // A table with two percentage columns otherwise gives the spare pixel
        // at odd widths to one pedal, including its plot and preset row.
        var size = new Size(Math.Max(2, width - width % 2), Math.Max(height, viewport.Height));
        if (pedals.Size != size) pedals.Size = size;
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

    // APP-03: атомарная команда SETCURVE применяет точки + режим кривой одной операцией.
    // UI не обновляется до подтверждающего GET (см. ApplyTelemetry).
    static string SetCurveCommand(bool isGas, int[] points, int curveMode)
    {
        return "SETCURVE " + (isGas ? "T " : "B ") +
               string.Join(",", Array.ConvertAll(points, x => x.ToString(CultureInfo.InvariantCulture))) +
               " " + curveMode.ToString(CultureInfo.InvariantCulture);
    }

    void ApplyPreset(ComboBox combo, bool isGas)
    {
        int pi = combo.SelectedIndex - 1;
        var store = GetPresetStore(isGas);
        if (pi < 0 || pi >= store.Items.Count) return;
        // R10: защита в действии, а не только блокировка контрола.
        ComboBox modeCombo = isGas ? curveGCombo : curveBCombo;
        if (modeCombo == null || modeCombo.SelectedIndex != UserCurve)
        {
            SyncPresetSelection(isGas);
            return;
        }
        CurvePreset preset = store.Items[pi];
        // M-01: при применении пресета всегда устанавливается режим UserCurve = 4,
        // независимо от ранее выбранного режима кривой.
        if (!SendChange(SetCurveCommand(isGas, preset.P, UserCurve)))
        {
            SyncPresetSelection(isGas);
            return;
        }
        // M-04: не сохранять выбор пресета на диск до подтверждения фактической
        // конфигурации контроллера через GET. Сохранение произойдёт в ApplyTelemetry
        // после успешного подтверждения. Состояние привязано к текущей сессии.
        connection.PendingPreset = new PendingPreset
        {
            PresetName = preset.Name,
            IsGas = isGas,
            ExpectedCurve = UserCurve,
            Session = connection
        };
        Array.Copy(preset.P, connection.PendingPreset.RequestedPoints, PointCount);
    }

    void ResetCustomCurve(bool isGas)
    {
        if ((isGas ? curveGCombo : curveBCombo).SelectedIndex != UserCurve) return;
        // M-02: сброс пользовательской кривой устанавливает линейные точки,
        // но сохраняет режим UserCurve = 4.
        SendChange(SetCurveCommand(isGas, LinearPoints(), UserCurve));
    }

    void SaveCurrentAsPreset(bool isGas, Func<string, string> prompt, Func<string, bool> confirmOverwrite)
    {
        if (!CanEditDevice) return;
        // R10: сохранение пресета доступно только в UserCurve.
        ComboBox saveModeCombo = isGas ? curveGCombo : curveBCombo;
        if (saveModeCombo == null || saveModeCombo.SelectedIndex != UserCurve) return;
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
        // R10: удаление пресета доступно только в UserCurve.
        ComboBox deleteModeCombo = isGas ? curveGCombo : curveBCombo;
        if (deleteModeCombo == null || deleteModeCombo.SelectedIndex != UserCurve) return;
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
        double v = (double)(raw - zero) / span * 65535.0;
        if (v < 0) v = 0;
        else if (v > 65535) v = 65535;
        // E10.2: округление half-up, как в прошивке (uint16_t)(output + 0.5f).
        return (int)Math.Floor(v + 0.5);
    }

    void UpdateTelemetryUI()
    {
        ProcessConnectionTimers(connection, Environment.TickCount);

        axisBLabel.Text = AxisPercent(axisBVal);
        axisGLabel.Text = AxisPercent(axisTVal);
        axisBBar.SetValue(axisBVal);
        axisGBar.SetValue(axisTVal);

        UpdateCurveMarkers();
        UpdateSensorStatus();
    }

    // E13.1/Q4 + E14.3 MX: красный «Нет сигнала» после 1000 мс непрерывного
    // valid=0 (SensorWarning и её таймер не изменяются); жёлтый «Настройте MAX» —
    // только при валидном канале, полном совместимом DATA и битe maxknown педали = 0.
    // При valid=0 жёлтый скрывается немедленно (пустая ячейка до порога), при
    // disconnect/без совместимого снимка обе ячейки пусты. Та же фиксированная
    // ячейка заголовка; геометрия не меняется.
    void UpdateSensorStatus()
    {
        int now = Environment.TickCount;
        UpdatePedalSensorStatus(statusBLabel, ref lastStatusB, validB, ref invalidSinceB, now, 1);
        UpdatePedalSensorStatus(statusGLabel, ref lastStatusT, validT, ref invalidSinceT, now, 2);
    }

    void UpdatePedalSensorStatus(Label label, ref string last, bool valid, ref int? since, int now, int maxKnownBit)
    {
        string text = SensorWarning(valid, ref since, now);
        Color color = Danger;
        if (valid && connection != null && compatibleTelemetryReceived &&
            (maxKnownMask & maxKnownBit) == 0)
        {
            text = MaxCalibrationWarning;
            color = MaxCalibrationColor;
        }
        SetSensorStatus(label, ref last, text, color);
    }

    string SensorWarning(bool valid, ref int? since, int now)
    {
        if (connection == null || !compatibleTelemetryReceived)
        {
            since = null;
            return "";
        }
        if (valid)
        {
            since = null;
            return "";
        }
        if (!since.HasValue) since = now;
        return unchecked(now - since.Value) >= 1000 ? "Нет сигнала" : "";
    }

    static void SetSensorStatus(Label label, ref string last, string text, Color color)
    {
        if (label == null) return;
        // Перерисовка только при смене текста или цвета.
        if (last == text && label.ForeColor == color) return;
        last = text;
        label.Text = text;
        label.ForeColor = color;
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

    // E14.3: отложенная фоновая проба отменяется ручным подключением —
    // ToggleConnect увеличивает connectionAttempt до Connect().
    bool AutoConnectAttemptValid(int attempt)
    {
        return autoConnectEnabled && connection == null && closingConnection == null &&
            attempt == connectionAttempt;
    }

    void TryAutoConnect()
    {
        if (!autoConnectEnabled || connection != null || closingConnection != null || searchingPort) return;
        searchingPort = true;
        int attempt = connectionAttempt;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string chosen = AutoConnectProbe();
            PostToUi(() =>
            {
                searchingPort = false;
                if (!AutoConnectAttemptValid(attempt) || string.IsNullOrEmpty(chosen)) return;
                portCombo.CancelPopup();
                if (!portCombo.Items.Contains(chosen)) portCombo.Items.Add(chosen);
                portCombo.SelectedItem = chosen;
                Connect(true);
            });
        });
    }

    // E9.3 APP-01: фоновый перебор кандидатов (не блокирует UI). До
    // подтверждения совместимости — только безопасная read-команда GET.
    string AutoConnectProbe()
    {
        List<string> candidates = FindPedalPorts();
        if (candidates.Count == 0) return null;
        string last = LoadLastPort();
        var ordered = new List<string>();
        if (!string.IsNullOrEmpty(last) &&
            candidates.Exists(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase)))
            ordered.Add(last);
        foreach (string c in candidates)
            if (!ordered.Exists(x => string.Equals(x, c, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(c);
        foreach (string c in ordered)
            if (ProbePort(c) == ProbeResult.Ok) return c;
        return null;
    }

    // E14.3: FormatError — повреждённый/неполный DATA; он не является доказанной
    // несовместимостью и не останавливает поиск внутри окна пробы.
    enum ProbeResult { Ok, Busy, Incompatible, NoResponse, FormatError }

    // Открывает порт, отправляет только GET, ждёт корректный DATA с proto.
    ProbeResult ProbePort(string portName)
    {
        SerialPort port = null;
        try
        {
            port = new SerialPort(portName, 115200);
            port.ReadTimeout = 100;
            port.WriteTimeout = 100;
            port.DtrEnable = true;
            port.RtsEnable = true;
            port.Open();
            // R7/L2: сброс reader-буфера при новом Connection до handshake GET.
            try { port.DiscardInBuffer(); } catch { }
            port.WriteLine("GET");
            ExchangeLog.Tx("GET");
            // E14.3 APP-03: общее окно 1500 мс через HasElapsed с unchecked-вычитанием;
            // сложение абсолютного signed TickCount ломается у переполнения.
            int started = Environment.TickCount;
            while (!HasElapsed(Environment.TickCount, started, 1500))
            {
                string line;
                try { line = port.ReadLine(); }
                catch (TimeoutException) { continue; }
                catch (InvalidOperationException) { return ProbeResult.NoResponse; }
                if (line == null) continue;
                line = line.Trim();
                if (line.StartsWith("DATA ", StringComparison.Ordinal))
                {
                    ProbeResult probed = ProbeData(line);
                    if (probed == ProbeResult.Ok) return ProbeResult.Ok;
                    if (probed == ProbeResult.Incompatible) return ProbeResult.Incompatible;
                    // Повреждённый DATA: не несовместимость и не стоп поиска —
                    // ждать следующий кадр в том же окне.
                }
            }
            return ProbeResult.NoResponse;
        }
        catch (UnauthorizedAccessException) { return ProbeResult.Busy; }
        catch (IOException) { return ProbeResult.Busy; }
        catch (Exception) { return ProbeResult.NoResponse; }
        finally { try { if (port != null) port.Dispose(); } catch { } }
    }

    static ProbeResult ProbeData(string line)
    {
        // E14.3: сначала строгая проверка формата полного снимка (как у живого
        // DATA). Отсутствующее/битое/несогласованное поле — FormatError;
        // Incompatible выносится только для форматально валидного кадра с
        // неподдерживаемыми proto/axmax/calapi. Множество Ok не меняется.
        var fields = ReadFields(line.Substring(5));
        if (fields == null) return ProbeResult.FormatError;
        string proto;
        if (!fields.TryGetValue("proto", out proto)) return ProbeResult.FormatError;
        if (!fields.ContainsKey("validB") || !fields.ContainsKey("validT") ||
            !fields.ContainsKey("zB") || !fields.ContainsKey("zT")) return ProbeResult.FormatError;
        int ax, probeCalapi;
        if (!TryField(fields, "axmax", int.MinValue, int.MaxValue, out ax) ||
            !TryField(fields, "calapi", int.MinValue, int.MaxValue, out probeCalapi))
            return ProbeResult.FormatError;
        // E14.2 (§2.1): полный калибровочный снимок обязателен для Probe Ok.
        // R5: тот же строгий валидатор снимка, что и у живого DATA.
        int probeSaved, probeKnown, probeMaxknown, probeGen, probeFlash, probeCs;
        uint probeRev;
        int pzB, psB, pzT, psT, pszB, pssB, pszT, pssT;
        if (!TryField(fields, "saved", 0, 1, out probeSaved) ||
            !TryField(fields, "known", 0, 3, out probeKnown) ||
            !TryField(fields, "maxknown", 0, 3, out probeMaxknown) ||
            !TryField(fields, "gen", 0, 65535, out probeGen) ||
            !TryField(fields, "flash", 0, 1, out probeFlash) ||
            !TryField(fields, "cs", 0, 2, out probeCs) ||
            !TryParseUintField(fields, "rev", out probeRev) ||
            (probeSaved == 0 && (probeKnown != 0 || probeMaxknown != 0 || probeGen != 0)) ||
            (probeCs == 1 && probeSaved != 1) ||
            !TryField(fields, "zB", -7999999, 7999999, out pzB) ||
            !TryField(fields, "sB", MinSpanMirror, MaxSpanMirror, out psB) ||
            !TryField(fields, "zT", -7999999, 7999999, out pzT) ||
            !TryField(fields, "sT", MinSpanMirror, MaxSpanMirror, out psT) ||
            !TryField(fields, "szB", -7999999, 7999999, out pszB) ||
            !TryField(fields, "ssB", MinSpanMirror, MaxSpanMirror, out pssB) ||
            !TryField(fields, "szT", -7999999, 7999999, out pszT) ||
            !TryField(fields, "ssT", MinSpanMirror, MaxSpanMirror, out pssT) ||
            !fields.ContainsKey("rawB") || !fields.ContainsKey("rawT") ||
            !fields.ContainsKey("axB") || !fields.ContainsKey("axT") ||
            !fields.ContainsKey("rejB") || !fields.ContainsKey("rejT") ||
            !fields.ContainsKey("dB") || !fields.ContainsKey("dT") ||
            !fields.ContainsKey("cB") || !fields.ContainsKey("cT") ||
            !fields.ContainsKey("customB") || !fields.ContainsKey("customT"))
            return ProbeResult.FormatError;
        long ptB = (long)pzB + psB, ptT = (long)pzT + psT;
        long ptSB = (long)pszB + pssB, ptST = (long)pszT + pssT;
        if (!(ptB > -RawLimitMirror && ptB < RawLimitMirror &&
              ptT > -RawLimitMirror && ptT < RawLimitMirror &&
              ptSB > -RawLimitMirror && ptSB < RawLimitMirror &&
              ptST > -RawLimitMirror && ptST < RawLimitMirror))
            return ProbeResult.FormatError;
        bool hasQ = fields.ContainsKey("q"), hasA = fields.ContainsKey("a");
        uint probeQ, probeA;
        if (hasQ != hasA ||
            (hasQ && (!TryParseUintField(fields, "q", out probeQ) || !TryParseUintField(fields, "a", out probeA))))
            return ProbeResult.FormatError;
        // M5: saved=0 — saved-пары в точности заводская база.
        if (probeSaved == 0 && !(pszB == 0 && pssB == 1500000 && pszT == 0 && pssT == 450000))
            return ProbeResult.FormatError;
        if (proto != ProtocolVersion || ax != AxisMax || probeCalapi != 1)
            return ProbeResult.Incompatible;
        return ProbeResult.Ok;
    }

    List<string> FindPedalPorts()
    {
        var result = new List<string>();
        try
        {
            var ports = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
            if (ports.Count == 0) return result;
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
                    string token = name.Substring(open + 1, close - open - 1).ToUpperInvariant();
                    if (ports.Contains(token) && !result.Contains(token)) result.Add(token);
                }
            }
        }
        catch { }
        return result;
    }

    static string LoadLastPort()
    {
        try { return File.Exists(LastPortFile) ? File.ReadAllText(LastPortFile).Trim() : null; }
        catch { return null; }
    }

    static void SaveLastPort(string portName)
    {
        if (string.IsNullOrEmpty(portName)) return;
        try
        {
            string dir = Path.GetDirectoryName(LastPortFile);
            if (dir != null) Directory.CreateDirectory(dir);
            File.WriteAllText(LastPortFile, portName);
        }
        catch { }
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
            // R7/L2: сброс reader-буфера при новом Connection до handshake GET.
            try { port.DiscardInBuffer(); } catch { }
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
        // E9.1: потеря связи закрывает калибровочные диалоги — сессия не
        // восстанавливается, пользователь начинает заново (план 6.4).
        CloseCalibrationDialogs();
        csVal = 0;
        savedCalExists = false;
        szB = ssB = szT = ssT = 0;
        savedVal = knownMask = maxKnownMask = genVal = flashVal = 0;
        revVal = 0;
        calApiSupported = false;
        savePending = false;
        Connection previous = connection;
        connection = null;
        if (previous != null)
        {
            previous.Closing = true;
            previous.ApplySince = previous.ResponseSince = null;
            previous.Followup = null;
            // R4: pending/recovery старой сессии очищаются при disconnect.
            previous.HasPending = false;
            previous.HasPendingGet = false;
            previous.CancelQueued = false;
            previous.RecoveryActive = false;
            previous.RecoveryCancelCount = 0;
            previous.ConfirmedAttempt = 0;
            hasCommitExpected = false;
            closingConnection = previous;
            connectBtn.Enabled = false;
        }
        CancelDrag();
        validB = validT = false;
        // E13.1: новая сессия — локальные предупреждения и таймеры сбрасываются.
        compatibleTelemetryReceived = false;
        invalidSinceB = invalidSinceT = null;
        lastStatusB = lastStatusT = null;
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
            session.LastSentCommand = cmd;
            ExchangeLog.Tx(cmd);
            session.ResponseSince = Environment.TickCount;
            return true;
        }
        catch (Exception e)
        {
            ConnectionFailed(session, e);
            return false;
        }
    }

    // E14.2 (§2.4): следующий адресный q процесса. 0 — пространство исчерпано:
    // выдачу прекратить и предложить перезапуск приложения после закрытия COM.
    uint NextQ()
    {
        if (nextQ == 0)
        {
            ShowCommandResult("Исчерпан счётчик адресных запросов: закройте COM и перезапустите приложение", true);
            return 0;
        }
        uint q = nextQ;
        nextQ = q == uint.MaxValue ? 0 : q + 1;
        return q;
    }

    static bool TryParseUintToken(string token, string key, out uint value)
    {
        value = 0;
        return token.StartsWith(key, StringComparison.Ordinal) &&
            uint.TryParse(token.Substring(key.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    // Разбор адресной команды для регистрации единственного ожидающего запроса.
    static bool TryParseAddressedCommand(string command, out string op, out char ch, out uint a, out uint q)
    {
        op = null; ch = '?'; a = 0; q = 0;
        if (string.IsNullOrEmpty(command)) return false;
        var parts = command.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        string head = parts[0];
        bool isCal = head.StartsWith("CAL0_", StringComparison.Ordinal) ||
                     head.StartsWith("CALMAX_", StringComparison.Ordinal) ||
                     head == "CAL_SAVE";
        if (!isCal && head != "GET") return false;
        op = head;
        bool ok = true;
        if (head == "GET")
        {
            uint qv = 0;
            ok = parts.Length == 2 && TryParseUintToken(parts[1], "q=", out qv) && qv != 0;
            q = qv; a = 0; ch = '?';
            return ok;
        }
        if (parts[1].Length != 1 || (parts[1][0] != 'B' && parts[1][0] != 'T')) return false;
        ch = parts[1][0];
        foreach (string token in parts)
        {
            uint v;
            if (TryParseUintToken(token, "a=", out v)) a = v;
            else if (TryParseUintToken(token, "q=", out v)) q = v;
        }
        return q != 0;
    }

    // GET с сохранением адресации: если ожидается адресный снимок, повторная
    // выдача получает новый q (тот же ожидаемый a) по §2.4.
    // R4: общий бюджет GET — не более 3 отправок на последовательность;
    // исчерпание исходной попытки ответить внутри бюджета — disconnect.
    bool NoteGetSent(Connection session)
    {
        if (session == null) return false;
        if (session.GetSeqCount >= 3)
        {
            ConnectionFailed(session, "Бюджет GET исчерпан: слишком много попыток подтверждения", true);
            return false;
        }
        session.GetSeqCount++;
        return true;
    }

    bool SendGetWithTimeout(Connection session)
    {
        if (session != null && session.HasPendingGet)
            return SendAddressedGet(session, session.PendingGetA);
        if (!NoteGetSent(session)) return false;
        return SendWithTimeout(session, "GET");
    }

    bool SendAddressedGet(Connection session, uint expectedA)
    {
        // R4: единый pending — адресный GET не создаётся параллельно команде.
        if (session.HasPending) return false;
        if (!NoteGetSent(session)) return false;
        uint q = NextQ();
        if (q == 0)
        {
            session.HasPendingGet = false;
            session.ResponseSince = null;
            return false;
        }
        session.HasPendingGet = true;
        session.PendingGetQ = q;
        session.PendingGetA = expectedA;
        return SendWithTimeout(session, "GET q=" + q);
    }

    // Read-back после потери ACK (§2.2 п.5): a в ответе может быть 0 (попытка
    // завершена) или прежним/новым a активной попытки — поэтому ожидаемый a
    // помечается sentinel MaxValue и сверяется гибко в HandleLine.
    bool SendAddressedGetFlex(Connection session)
    {
        return SendAddressedGet(session, uint.MaxValue);
    }

    static bool IsCalibrationOp(string op)
    {
        return op != null && (op.StartsWith("CAL0_", StringComparison.Ordinal) ||
                              op.StartsWith("CALMAX_", StringComparison.Ordinal) ||
                              op == "CAL_SAVE");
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
        ExchangeLog.Event("CONN_FAILED error=" + error + " msg=" + (message ?? ""));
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
            // E14.2 (§2.2 п.5/§2.4): потерян адресный ACK — сначала read-back
            // GET (один раз на ожидающую команду), без повторной записи.
            // R4: recovery Cancel допускает ровно один повтор при потере его ACK.
            bool recoveryRepeat = session.RecoveryActive &&
                session.PendingOp != null && session.PendingOp.EndsWith("_CANCEL", StringComparison.Ordinal) &&
                session.RecoveryCancelCount < 2;
            if (session.HasPending && (!session.ReadBackTried || recoveryRepeat))
            {
                session.ReadBackTried = true;
                session.RecoveryActive = true;
                if (!recoveryRepeat) session.RecoveryCancelCount = 0;
                session.ReadBackOp = session.PendingOp;
                session.ReadBackQ = session.PendingQ;
                session.ReadBackIsGas = session.PendingCh == 'T';
                session.ReadBackCancelOp = session.PendingOp == "CAL_SAVE"
                    ? (saveKindZero ? "CAL0_CANCEL" : "CALMAX_CANCEL")
                    : session.PendingOp.StartsWith("CAL0_", StringComparison.Ordinal) ? "CAL0_CANCEL" : "CALMAX_CANCEL";
                session.HasPending = false;
                session.State = LinkState.Refreshing;
                session.GetAttempts = 0;
                SendAddressedGetFlex(session);
                return;
            }
            // E14.2 (§3): до трёх GET включая первый (Version/Refreshing
            // подтверждение), затем безопасное отключение с причиной.
            // Повторный адресный GET получает новый q (SendGetWithTimeout).
            if ((session.State == LinkState.Version || session.State == LinkState.Refreshing) &&
                session.GetAttempts < 2)
            {
                session.GetAttempts++;
                SendGetWithTimeout(session);
            }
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

    // E14.6 R10: пользовательские пресеты доступны только в режиме UserCurve,
    // отдельно для каждой педали. Сохранённый выбор при этом не сбрасывается.
    void UpdatePresetControls()
    {
        bool available = DeviceControlsAvailable;
        bool brakeUser = available && curveBCombo != null && curveBCombo.SelectedIndex == UserCurve;
        bool throttleUser = available && curveGCombo != null && curveGCombo.SelectedIndex == UserCurve;
        if (presetBCombo != null) presetBCombo.Enabled = brakeUser;
        if (presetBSaveBtn != null) presetBSaveBtn.Enabled = brakeUser;
        if (presetBDeleteBtn != null) presetBDeleteBtn.Enabled = brakeUser;
        if (presetGCombo != null) presetGCombo.Enabled = throttleUser;
        if (presetGSaveBtn != null) presetGSaveBtn.Enabled = throttleUser;
        if (presetGDeleteBtn != null) presetGDeleteBtn.Enabled = throttleUser;
    }

    void SetDeviceEditing()
    {
        bool available = DeviceControlsAvailable;
        connectionCheck.Confirmed = available && connection.Confirmed;
        foreach (Control control in deviceControls)
            if (control.Enabled != available) control.Enabled = available;
        UpdateCurveResetButtons();
        UpdatePresetControls();
        UpdateCalibrationButtons();
        UpdateCurveMarkers();
    }

    // E9.1: пока активна транзакция калибровки, прошивка блокирует любую запись.
    // Приложение обязано блокировать её заранее: heartbeat (PING) не должен
    // делать кнопки записи доступными через SetDeviceEditing.
    static bool CalibrationCommandAllowed(string command)
    {
        return command == "PING" || command == "GET" || command.StartsWith("GET ", StringComparison.Ordinal) ||
               command == "STATUS" ||
               command.StartsWith("STREAM ", StringComparison.Ordinal) ||
               command.StartsWith("DIAG", StringComparison.Ordinal) ||
               command.StartsWith("CAL", StringComparison.Ordinal);
    }

    // E14.2 (§2.5/§3): при flash=1 доступны чтение и явный LOAD без записи;
    // START/Save и прочие записи блокируются на клиенте до результата.
    bool FlashWriteAllowed(string command)
    {
        if (flashVal != 1) return true;
        if (command.StartsWith("GET", StringComparison.Ordinal) || command == "PING" ||
            command.StartsWith("STREAM", StringComparison.Ordinal) ||
            command.StartsWith("DIAG", StringComparison.Ordinal) || command == "LOAD")
            return true;
        // Не-START/SAVE калибровочные действия (COMMIT/RETRY/CANCEL) записью не являются.
        if (command.StartsWith("CAL", StringComparison.Ordinal) &&
            !command.StartsWith("CAL0_START", StringComparison.Ordinal) &&
            !command.StartsWith("CALMAX_START", StringComparison.Ordinal) &&
            !command.StartsWith("CAL_SAVE", StringComparison.Ordinal))
            return true;
        return false;
    }

    bool SendChange(string command, string followup = null)
    {
        // E9.1: heartbeat идёт отдельным путём и не трогает состояние команды.
        if (command == "PING") return SendHeartbeat();
        // Калибровочные команды должны проходить, пока диалог ждёт ответа
        // на предыдущую команду (состояние Changing).
        bool calibrationCommand = command.StartsWith("CAL", StringComparison.Ordinal);
        if (dragIndex >= 0) return false;
        if (!CanEditDevice && !(calibrationCommand && DeviceControlsAvailable)) return false;
        if (csVal == 2 && !CalibrationCommandAllowed(command))
        {
            ShowCommandResult("Калибровка выполняется: изменение настроек заблокировано", true);
            return false;
        }
        if (!FlashWriteAllowed(command))
        {
            ShowCommandResult("Исход последней записи Flash не определён: доступно только чтение и LOAD", true);
            return false;
        }
        // E14.2 (§3): один ожидающий адресный запрос на сеанс.
        string pendingOp; char pendingCh; uint pendingA, pendingQ;
        bool addressed = TryParseAddressedCommand(command, out pendingOp, out pendingCh, out pendingA, out pendingQ);
        // R4: единый pending на сеанс — команда и GET не живут параллельно.
        if (addressed && (connection.HasPending || connection.HasPendingGet))
        {
            // §2.4: закрытие/Cancel во время ожидающей команды не отправляется
            // немедленно, а ставится в очередь до её завершения (a попытки к
            // этому моменту уже подтверждён приёмом START/RETRY).
            if (pendingOp.EndsWith("_CANCEL", StringComparison.Ordinal))
            {
                connection.CancelQueued = true;
                connection.CancelOp = pendingOp;
                connection.CancelIsGas = pendingCh == 'T';
                return true;
            }
            return false;
        }
        if (ApplyPending)
        {
            ShowCommandResult("Дождитесь применения настроек", false);
            return false;
        }
        Connection session = connection;
        if (addressed)
        {
            session.HasPending = true;
            session.PendingOp = pendingOp;
            session.PendingCh = pendingCh;
            session.PendingA = pendingA;
            session.PendingQ = pendingQ;
            // R4/§2.4: ReadBackTried и счётчик recovery-Cancel сбрасывает
            // только новый START пользователя, не регистрация команды.
            if (pendingOp.EndsWith("_START", StringComparison.Ordinal))
            {
                session.ReadBackTried = false;
                session.RecoveryCancelCount = 0;
                session.RecoveryActive = false;
                // H4 (reaudit): неизменяемый baseline на START (не на Save).
                hasStartBaseline = true;
                startBaselineGas = pendingCh == 'T';
                startBaselineGen = genVal;
                startBaselineKnown = knownMask;
                startBaselineMaxKnown = maxKnownMask;
                startBaselineSavedVal = savedVal;
                startBaselineSelfZ = startBaselineGas ? szT : szB;
                startBaselineSelfS = startBaselineGas ? ssT : ssB;
                startBaselineOtherZ = startBaselineGas ? szB : szT;
                startBaselineOtherS = startBaselineGas ? ssB : ssT;
                hasCommitExpected = false;
            }
        }
        session.State = LinkState.Changing;
        session.Followup = followup;
        SetDeviceEditing();
        bool sent = SendWithTimeout(session, command);
        if (!sent && addressed) session.HasPending = false;
        return sent;
    }

    // E9.1: heartbeat (PING) не должен нарушать состояние основной команды,
    // блокировать телеметрию, перезаписывать ожидание другого ответа
    // (ResponseSince/Followup) или вызывать ложное переподключение. Ответ
    // PONG подтверждает только живость прошивки и обрабатывается отдельно.
    bool SendHeartbeat()
    {
        Connection session = connection;
        if (session == null || session.Closing || session.State == LinkState.Incompatible) return false;
        // R4: на время recovery диалогный heartbeat заморожен (PING не
        // продлевает firmware-таймаут и не гоняется с recovery).
        if (session.RecoveryActive) return false;
        try
        {
            session.WriteLine("PING");
            ExchangeLog.Tx("PING");
            return true;
        }
        catch (Exception e)
        {
            ConnectionFailed(session, e);
            return false;
        }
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
                            ExchangeLog.Rx(line);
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

        // E9.1: PONG — подтверждение heartbeat. Не меняет состояние команды,
        // ResponseSince или Followup и не закрывает сессию.
        if (line == "PONG") return;

        // E9.1: CAL*_PROGRESS — потоковый прогресс калибровки
        if (line.StartsWith("CAL0_PROGRESS ", StringComparison.Ordinal) ||
            line.StartsWith("CALMAX_PROGRESS ", StringComparison.Ordinal))
        {
            // Формат: CAL*_PROGRESS <B|T> stage=K/N phase=PHASE pct=NN stable=0|1 range=R
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 6)
            {
                string channel = parts[1];
                bool isGas = channel == "T";
                int stage = 0, total = 0, percent = 0, range = 0, hold = 0;
                bool stable = false;
                string phase = "", attempt = "none", rejectReason = "";
                uint attemptId = 0;
                bool hasAttemptId = false;
                for (int i = 2; i < parts.Length; i++)
                {
                    if (parts[i].StartsWith("stage=")) { var st = parts[i].Substring(6).Split('/'); if (st.Length == 2) { int.TryParse(st[0], out stage); int.TryParse(st[1], out total); } }
                    else if (parts[i].StartsWith("phase=")) phase = parts[i].Substring(6);
                    else if (parts[i].StartsWith("pct=")) int.TryParse(parts[i].Substring(4), out percent);
                    else if (parts[i].StartsWith("stable=")) stable = parts[i].Substring(7) == "1";
                    else if (parts[i].StartsWith("range=")) int.TryParse(parts[i].Substring(6), out range);
                    else if (parts[i].StartsWith("hold=")) int.TryParse(parts[i].Substring(5), out hold);
                    else if (parts[i].StartsWith("attempt=")) attempt = parts[i].Substring(8);
                    else if (parts[i].StartsWith("reason=")) rejectReason = parts[i].Substring(7);
                    else if (parts[i].StartsWith("a=")) { hasAttemptId = uint.TryParse(parts[i].Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out attemptId); }
                }
                // R4/M4: событие — только подтверждённой попытки, её канала и вида.
                bool zeroKind = line.StartsWith("CAL0_PROGRESS ", StringComparison.Ordinal);
                if (!hasAttemptId || attemptId != session.ConfirmedAttempt) return;
                if (channel.Length != 1 || channel[0] != session.AttemptCh) return;
                if (zeroKind != session.AttemptKindZero) return;
                if (attempt == "rejected" && rejectReason.Length > 0)
                    ExchangeLog.Event("CAL_PROGRESS_REJECTED reason=" + rejectReason + " ch=" + channel);
                UpdateCalibrationDialog(session, isGas, zeroKind, phase, stage, total, percent, stable, range, hold, attempt, attemptId, rejectReason);
            }
            return;
        }

        // E9.1: CAL*_CANDIDATE — готовый кандидат для Preview
        if (line.StartsWith("CAL0_CANDIDATE ", StringComparison.Ordinal) ||
            line.StartsWith("CALMAX_CANDIDATE ", StringComparison.Ordinal))
        {
            // Формат: CAL*_CANDIDATE <B|T> z=<zero> s=<span>
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4)
            {
                string channel = parts[1];
                bool isGas = channel == "T";
                int candidateZero = 0, candidateSpan = 0;
                uint attemptId = 0;
                bool hasAttemptId = false;
                for (int i = 2; i < parts.Length; i++)
                {
                    if (parts[i].StartsWith("z=")) int.TryParse(parts[i].Substring(2), out candidateZero);
                    else if (parts[i].StartsWith("s=")) int.TryParse(parts[i].Substring(2), out candidateSpan);
                    else if (parts[i].StartsWith("a=")) hasAttemptId = uint.TryParse(parts[i].Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out attemptId);
                }
                // R4/M4: событие — только подтверждённой попытки, её канала и вида.
                bool zeroKind = line.StartsWith("CAL0_CANDIDATE ", StringComparison.Ordinal);
                if (!hasAttemptId || attemptId != session.ConfirmedAttempt) return;
                if (channel.Length != 1 || channel[0] != session.AttemptCh) return;
                if (zeroKind != session.AttemptKindZero) return;
                ShowCalibrationCandidate(session, isGas, zeroKind, candidateZero, candidateSpan, attemptId);
            }
            return;
        }

        // R4/M4 (§2.4): CAL_ABORT <B|T> kind=.. a=.. reason=.. — позиционный канал.
        if (line.StartsWith("CAL_ABORT ", StringComparison.Ordinal))
        {
            // Формат: "CAL_ABORT B kind=ZERO a=123 reason=sensor"
            if (line.Length < 12 || (line[10] != 'B' && line[10] != 'T') || line[11] != ' ')
                return;
            char abortCh = line[10];
            var abortFields = ReadFields(line.Substring(12));
            string abortKind, abortReason, abortAText;
            uint abortA;
            if (abortFields == null ||
                !abortFields.TryGetValue("kind", out abortKind) ||
                !abortFields.TryGetValue("reason", out abortReason) ||
                !abortFields.TryGetValue("a", out abortAText) ||
                !uint.TryParse(abortAText, NumberStyles.None, CultureInfo.InvariantCulture, out abortA))
                return;
            bool abortZeroKind = abortKind == "ZERO";
            if (!abortZeroKind && abortKind != "MAX") return;
            // M4 (reaudit): при потерянном START/RETRY ACK подтверждённой попытки
            // ещё нет — abort по a=q потерянной команды (ReadBackQ) в recovery
            // эпизоде принимается с каналом/видом read-back операции.
            bool abortMatch = abortA == session.ConfirmedAttempt && abortCh == session.AttemptCh &&
                              abortZeroKind == session.AttemptKindZero;
            if (!abortMatch && session.RecoveryActive && abortA == session.ReadBackQ &&
                abortCh == (session.ReadBackIsGas ? 'T' : 'B') &&
                session.ReadBackOp != null &&
                abortZeroKind == session.ReadBackOp.StartsWith("CAL0_", StringComparison.Ordinal))
                abortMatch = true;
            if (!abortMatch)
                return;  // устаревшее событие прежней попытки
            ExchangeLog.Event("CAL_ABORT " + line);
            // R4: валидный abort во время recovery немедленно завершает эпизод:
            // pending/recovery очищаются, далее один resync-GET a=0 в новом бюджете.
            session.HasPending = false;
            session.HasPendingGet = false;
            session.ResponseSince = null;
            session.RecoveryActive = false;
            session.RecoveryCancelCount = 0;
            session.CancelQueued = false;
            session.ConfirmedAttempt = 0;
            hasCommitExpected = false;
            savePending = false;
            CloseCalibrationDialogs();
            if (session.State != LinkState.Incompatible)
            {
                session.State = LinkState.Refreshing;
                session.GetAttempts = 0;
                session.GetSeqCount = 0;
                SendAddressedGet(session, 0);
            }
            return;
        }

        // E14.2 (§2.4): адресный отказ команды калибровки/GET. Сверяется с
        // единственным ожидающим запросом; чужой/устаревший кадр игнорируется.
        if (line.StartsWith("ERR ", StringComparison.Ordinal) &&
            line.IndexOf(" op=", StringComparison.Ordinal) >= 0)
        {
            var errFields = ReadFields(line);
            string errOp = null, errChText = null, errAText = null, errQText = null;
            uint errA = 0, errQ = 0;
            bool hasErrA = errFields != null && errFields.TryGetValue("a", out errAText) &&
                           uint.TryParse(errAText, NumberStyles.None, CultureInfo.InvariantCulture, out errA);
            bool parsed = errFields != null &&
                          errFields.TryGetValue("op", out errOp) &&
                          errFields.TryGetValue("q", out errQText) &&
                          uint.TryParse(errQText, NumberStyles.None, CultureInfo.InvariantCulture, out errQ);
            if (!parsed) return;
            errFields.TryGetValue("ch", out errChText);
            // R4: GET ERR — отказ ожидания GET с повтором в общем бюджете (новый q),
            // а не переход в Ready. Сверка по q обязательна; a — при наличии поля
            // (прошивка эмитит a=; совместимость с кадром без a= — только по q).
            if (errOp == "GET")
            {
                if (!session.HasPendingGet) return;
                bool flexErr = session.PendingGetA == uint.MaxValue;
                uint expectedGetA = session.PendingGetA;
                if (errQ != session.PendingGetQ ||
                    (hasErrA && !(errA == expectedGetA ||
                      (flexErr && (errA == 0 || errA == session.ConfirmedAttempt || errA == session.ReadBackQ)))))
                    return;
                session.HasPendingGet = false;
                session.ResponseSince = null;
                // M4 (reaudit): GET ERR — промежуточный отказ, recovery НЕ завершён:
                // RecoveryActive и заморозка heartbeat сохраняются до разрешающего
                // DATA / CAL_ABORT / disconnect.
                session.State = LinkState.Refreshing;
                session.GetAttempts++;
                SendAddressedGet(session, expectedGetA);
                return;
            }
            if (!session.HasPending || !hasErrA) return;
            uint expectedErrA = errOp.EndsWith("_START", StringComparison.Ordinal) ? 0 : session.PendingA;
            char errCh = errChText != null && errChText.Length == 1 ? errChText[0] : '?';
            if (errOp != session.PendingOp || errQ != session.PendingQ || errA != expectedErrA ||
                (session.PendingOp != "GET" && errCh != session.PendingCh))
                return;
            session.HasPending = false;
            session.ResponseSince = null;
            bool terminalSave = errOp == "CAL_SAVE";
            if (terminalSave) { savePending = false; session.ConfirmedAttempt = 0; }
            if (!terminalSave && session.CancelQueued && session.ConfirmedAttempt != 0)
            {
                string queuedOp = session.CancelOp;
                bool queuedGas = session.CancelIsGas;
                session.CancelQueued = false;
                SendChange(CalibrationAttemptCommand(queuedOp, queuedGas));
                return;
            }
            // R4/M4: отказанный RETRY оставляет Preview (диалог не в Collecting).
            if (errOp.EndsWith("_RETRY", StringComparison.Ordinal))
            {
                ExchangeLog.Event("CAL_RETRY_REFUSED " + line);
            }
            else if (line.IndexOf("inactive", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("busy", StringComparison.Ordinal) >= 0)
                CloseCalibrationDialogs();
            else
                ShowCalibrationError(line);
            if (session.State != LinkState.Incompatible)
            {
                session.State = LinkState.Refreshing;
                session.GetAttempts = 0;
                SendAddressedGet(session, terminalSave ? 0 : session.ConfirmedAttempt);
            }
            return;
        }

        // E9.1: firmware abort транзакции (фатальные) — закрыть диалог, resync.
        // R4: plain ERR при живом адресном pending игнорируется целиком.
        if (line == "ERR timeout" || line == "ERR sensor" ||
            line == "ERR heartbeat" || line == "ERR usb lost")
        {
            if (session.HasPending || session.HasPendingGet) return;
            ExchangeLog.Event("CAL_ABORT " + line);
            session.ResponseSince = null;
            CloseCalibrationDialogs();
            csVal = 0;
            savePending = false;
            session.State = LinkState.Refreshing;
            SendGetWithTimeout(session);
            return;
        }
        // E9.1: отклонение попытки (не фатально) — текст несёт progress attempt=rejected.
        if (line == "ERR early release" || line == "ERR unstable") return;
        // E9.1: ошибки cal-команд — сбросить ResponseSince и синхронизироваться через GET,
        // чтобы не было ложного таймаута/переподключения.
        if (line.StartsWith("ERR cal", StringComparison.Ordinal) ||
            line.StartsWith("ERR deprecated", StringComparison.Ordinal))
        {
            // R4: plain ERR при живом адресном pending игнорируется целиком.
            if (session.HasPending || session.HasPendingGet) return;
            session.ResponseSince = null;
            // «inactive»/«busy» — транзакция уже завершена/не наша: закрываем диалог.
            if (line.IndexOf("inactive", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("busy", StringComparison.Ordinal) >= 0)
                CloseCalibrationDialogs();
            else
                ShowCalibrationError(line);
            if (session.State != LinkState.Incompatible)
            {
                session.State = LinkState.Refreshing;
                SendGetWithTimeout(session);
            }
            return;
        }

        if (line.StartsWith("DATA ", StringComparison.Ordinal))
        {
            if (session.State != LinkState.Version && session.State != LinkState.Refreshing) return;
            bool connecting = session.State == LinkState.Version;
            var fields = ReadFields(line.Substring(5));
            // R4: адресация ДО публикации — при живом адресном GET любой
            // DATA, не совпадающий по q (и a — точное или flex), игнорируется
            // целиком: без ApplyTelemetry, без сброса таймера, без повторов GET.
            if (session.HasPendingGet)
            {
                bool earlyMatch = false;
                if (fields != null)
                {
                    uint dq, da;
                    bool flexEarly = session.PendingGetA == uint.MaxValue;
                    earlyMatch = TryParseUintField(fields, "q", out dq) &&
                                 TryParseUintField(fields, "a", out da) &&
                                 dq == session.PendingGetQ &&
                                 (da == session.PendingGetA ||
                                  (flexEarly && (da == 0 || da == session.ConfirmedAttempt || da == session.ReadBackQ)));
                }
                if (!earlyMatch) return;
            }
            if (fields == null)
            {
                // M-03: дублирующееся поле — ошибка формата
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET: дублирующееся поле", true);
                }
                return;
            }
            string version;
            string proto;
            bool hasVersion = fields.TryGetValue("ver", out version);
            bool hasProto = fields.TryGetValue("proto", out proto);
            // R5: подпись версии — только после принятия полного снимка ниже.
            if (!hasProto || string.IsNullOrEmpty(proto))
            {
                // M-03: отсутствующее поле протокола — ошибка формата
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET: отсутствует proto", true);
                }
                return;
            }
            if (!IsValidVersion(proto))
            {
                // M-03: недопустимое значение proto — ошибка формата
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET: недопустимый proto", true);
                }
                return;
            }
            if (!hasVersion || string.IsNullOrEmpty(version) || !IsValidVersion(version))
            {
                // M-03: отсутствующий или недопустимый ver — ошибка формата (версия прошивки обязательна)
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET: недопустимая версия прошивки", true);
                }
                return;
            }
            // APP-02: обязательные поля обеих педалей проверяются до решения о
            // несовместимости протокола. Проверка только читает поля через
            // TryPedal и не изменяет состояние приложения (в отличие от ApplyTelemetry).
            PedalState probeBrake, probeThrottle;
            if (!TryPedal(fields, "B", true, out probeBrake) ||
                !TryPedal(fields, "T", true, out probeThrottle))
            {
                // APP-02: битый кадр — ошибка формата, а не несовместимая прошивка
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET", true);
                }
                return;
            }
            if (proto != ProtocolVersion)
            {
                // M-03: несовместимая версия протокола — достоверно установленная
                // несовместимость (DATA прошёл валидацию обязательных полей)
                session.ResponseSince = null;
                session.State = LinkState.Incompatible;
                statusLbl.Text = "Требуется протокол " + ProtocolVersion;
                statusLbl.ForeColor = Danger;
                ShowCommandResult("Протокол: " + proto, true);
                SetDeviceEditing();
                return;
            }
            // E10: проверка диапазона оси до применения телеметрии и изменения
            // настроек — при каждом подключении/переподключении.
            string axmaxText;
            int axmax;
            if (!fields.TryGetValue("axmax", out axmaxText) ||
                !int.TryParse(axmaxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out axmax))
            {
                // R5 (§2.1): отсутствующий/нечисловой axmax — ошибка формата DATA
                // с ограниченным повтором GET, а не несовместимость.
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET: отсутствует axmax", true);
                }
                return;
            }
            if (axmax != AxisMax)
            {
                session.ResponseSince = null;
                session.State = LinkState.Incompatible;
                statusLbl.Text = "Несовместимый диапазон оси (ожидается axmax=" + AxisMax + ")";
                statusLbl.ForeColor = Danger;
                ShowCommandResult("axmax=" + axmaxText, true);
                SetDeviceEditing();
                return;
            }
            // E14.2 (§2.1): явно неподдерживаемый calapi — несовместимость;
            // отсутствующее/битое поле обработает валидация снимка ниже как
            // ошибку формата с ограниченным повтором GET.
            string calapiText;
            int calapiVal;
            if (fields.TryGetValue("calapi", out calapiText) &&
                int.TryParse(calapiText, NumberStyles.Integer, CultureInfo.InvariantCulture, out calapiVal) &&
                calapiVal != 1)
            {
                session.ResponseSince = null;
                session.State = LinkState.Incompatible;
                statusLbl.Text = "Требуется calapi=1";
                statusLbl.ForeColor = Danger;
                ShowCommandResult("calapi=" + calapiText, true);
                SetDeviceEditing();
                return;
            }
            // E14.2 (§2.4): обычный DATA без q/a не завершает адресный GET и
            // не подтверждает Preview/Save ожидающего запроса.
            uint dataQ = 0, dataA = 0;
            bool hasDataQ = TryParseUintField(fields, "q", out dataQ);
            bool hasDataA = TryParseUintField(fields, "a", out dataA);
            bool flexGet = session.HasPendingGet && session.PendingGetA == uint.MaxValue;
            bool addressedMatch = session.HasPendingGet && hasDataQ && hasDataA &&
                                  dataQ == session.PendingGetQ &&
                                  (dataA == session.PendingGetA ||
                                   (flexGet && (dataA == 0 || dataA == session.ConfirmedAttempt ||
                                                dataA == session.ReadBackQ)));
            // R4: flex read-back с активной попыткой (a≠0) Verify/Preview НЕ запускает.
            bool allowCalibrationConfirm = (!session.HasPendingGet || addressedMatch) &&
                                           !(flexGet && hasDataA && dataA != 0);
            if (!ApplyTelemetry(fields, true, allowCalibrationConfirm))
            {
                // APP-02: ошибка формата DATA — ограниченный повтор GET
                session.ResponseSince = null;
                session.FormatAttempts++;
                if (session.FormatAttempts < 3)
                {
                    SendGetWithTimeout(session);
                }
                else
                {
                    session.FormatAttempts = 0;
                    ConnectionFailed(session, "Некорректный ответ на GET", true);
                }
                return;
            }
            session.FormatAttempts = 0;
            ShowFirmwareVersion(version);
            bool wasPendingGet = session.HasPendingGet;
            if (addressedMatch) session.HasPendingGet = false;
            session.LastTelemetry = Environment.TickCount;
            // Обычный DATA при ожидающем адресном GET: значения применены, но
            // запрос не завершён — состояние/таймер остаются Refreshing (§2.4).
            if (wasPendingGet && !addressedMatch) return;
            session.GetAttempts = 0;
            session.GetSeqCount = 0;  // R4: успешное завершение последовательности сбрасывает бюджет
            session.ResponseSince = null;
            session.State = connecting ? LinkState.Stream : LinkState.Ready;
            SetDeviceEditing();
            // Полный GET завершил ожидание (в том числе CAL*_CANCEL): только
            // теперь владельцу можно показать восстановленное состояние.
            ResumeOwnerRepaint();
            // E14.2 (§2.2 п.5): read-back показал ещё активную свою попытку —
            // завершить её Cancel без повторного Save.
            if (addressedMatch && flexGet && hasDataA && dataA != 0)
            {
                session.ConfirmedAttempt = dataA;
                session.AttemptCh = session.ReadBackIsGas ? 'T' : 'B';
                if (session.ReadBackOp != null && session.ReadBackOp.StartsWith("CAL", StringComparison.Ordinal))
                {
                    // Вид попытки восстанавливаем из операции read-back.
                    session.AttemptKindZero = session.ReadBackOp.StartsWith("CAL0_", StringComparison.Ordinal);
                }
                // R4: recovery Cancel — не более одного повтора за эпизод.
                if (session.RecoveryCancelCount >= 2)
                {
                    ExchangeLog.Event("CAL_RECOVERY_CANCEL_LIMIT ch=" + session.AttemptCh + " a=" + dataA);
                    session.RecoveryActive = false;
                    ShowCalibrationError("ERR cal stale ch=" + session.AttemptCh);
                    session.GetSeqCount = 0;
                    session.State = LinkState.Refreshing;
                    SendAddressedGetFlex(session);
                    return;
                }
                session.RecoveryCancelCount++;
                SendChange(CalibrationAttemptCommand(session.ReadBackCancelOp, session.ReadBackIsGas));
                // R4/§8: по операциям — COMMIT flex не восстанавливает Preview,
                // диалог уходит в ошибку; Save flex a=attempt — Cancel без Verify.
                if (session.ReadBackOp != null &&
                    (session.ReadBackOp.EndsWith("_COMMIT", StringComparison.Ordinal) ||
                     session.ReadBackOp == "CAL_SAVE"))
                {
                    hasCommitExpected = false;
                    ShowCalibrationError("ERR cal stale ch=" + session.AttemptCh);
                }
                return;
            }
            // R4/§8: COMMIT flex a=0 — COMMIT отклонён/потерян, диалог в Error, Save запрещён.
            if (addressedMatch && flexGet && hasDataA && dataA == 0 &&
                session.ReadBackOp != null && session.ReadBackOp.EndsWith("_COMMIT", StringComparison.Ordinal))
            {
                hasCommitExpected = false;
                ShowCalibrationError("ERR cal stale ch=" + (session.ReadBackIsGas ? "T" : "B"));
            }
            // R4/M4 (final audit): разрешающий адресный DATA с a=0 завершает
            // recovery-эпизод (в т.ч. обычный followup GET после подтверждённого
            // recovery-CANCEL) — heartbeat размораживается.
            if (addressedMatch && hasDataA && dataA == 0) session.RecoveryActive = false;
            // R4/§2.4: очередь Cancel после терминального Save-ACK флашится
            // только по GET-результату: a=0 — cancel сброшен; a=attempt — авто-Cancel.
            if (addressedMatch && session.CancelQueued)
            {
                session.CancelQueued = false;
                if (hasDataA && dataA != 0 && dataA == session.ConfirmedAttempt)
                {
                    string queuedOp2 = session.CancelOp;
                    bool queuedGas2 = session.CancelIsGas;
                    SendChange(CalibrationAttemptCommand(queuedOp2, queuedGas2));
                    return;
                }
            }
            if (connecting)
            {
                // E9.3 APP-01: запоминаем порт только после успешной проверки
                // протокола и корректного DATA.
                SaveLastPort(session.Port.PortName);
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
            // R4: plain OK/ERR при живом адресном pending игнорируется целиком
            // (ожидание и его таймер не завершаются, состояние не меняется).
            if (session.HasPending && line.IndexOf(" op=", StringComparison.Ordinal) < 0) return;
            // E14.2 (§2.4): адресный OK сверяется с единственным ожидающим
            // запросом сеанса; чужой/устаревший кадр ожидание не завершает.
            string matchedOp = null;
            bool terminalAttempt = false;
            if (ok && line.IndexOf(" op=", StringComparison.Ordinal) >= 0)
            {
                var ackFields = ReadFields(line);
                string ackOp = null, ackChText = null, ackAText = null, ackQText = null;
                uint ackA = 0, ackQ = 0;
                bool parsedAck = ackFields != null &&
                                 ackFields.TryGetValue("op", out ackOp) &&
                                 ackFields.TryGetValue("a", out ackAText) &&
                                 ackFields.TryGetValue("q", out ackQText) &&
                                 uint.TryParse(ackAText, NumberStyles.None, CultureInfo.InvariantCulture, out ackA) &&
                                 uint.TryParse(ackQText, NumberStyles.None, CultureInfo.InvariantCulture, out ackQ);
                if (!parsedAck || !session.HasPending) return;
                ackFields.TryGetValue("ch", out ackChText);
                char ackCh = ackChText != null && ackChText.Length == 1 ? ackChText[0] : '?';
                bool isStartOrRetry = ackOp.EndsWith("_START", StringComparison.Ordinal) ||
                                      ackOp.EndsWith("_RETRY", StringComparison.Ordinal);
                uint expectedAckA = isStartOrRetry ? ackQ : session.PendingA;
                if (ackOp != session.PendingOp || ackQ != session.PendingQ ||
                    ackA != expectedAckA ||
                    (session.PendingOp != "GET" && ackCh != session.PendingCh))
                    return;
                matchedOp = session.PendingOp;
                session.HasPending = false;
                if (isStartOrRetry)
                {
                    session.ConfirmedAttempt = ackA;
                    session.AttemptCh = session.PendingCh;
                    session.AttemptKindZero = ackOp.StartsWith("CAL0_", StringComparison.Ordinal);
                    // R4/M4: диалог переходит в Collecting только по ACK.
                    ConfirmCalibrationStarted(session, ackOp, ackCh, ackA);
                }
                // R4: COMMIT ACK — источник expected (z/s/sz/ss).
                if (matchedOp.EndsWith("_COMMIT", StringComparison.Ordinal))
                {
                    int cz = 0, csp = 0, csz = 0, css = 0;
                    bool coordsOk = TryField(ackFields, "z", -7999999, 7999999, out cz) &&
                                    TryField(ackFields, "s", 1000, 10000000, out csp) &&
                                    TryField(ackFields, "sz", -7999999, 7999999, out csz) &&
                                    TryField(ackFields, "ss", 1000, 10000000, out css);
                    hasCommitExpected = coordsOk;
                    if (coordsOk)
                    {
                        commitExpectedZ = cz; commitExpectedS = csp;
                        commitExpectedSz = csz; commitExpectedSs = css;
                        commitExpectedGas = ackCh == 'T';
                    }
                    else
                    {
                        ExchangeLog.Event("CAL_COMMIT_ACK_NO_COORDS op=" + matchedOp + " line=" + line);
                    }
                }
                terminalAttempt = matchedOp == "CAL_SAVE" ||
                                  matchedOp.EndsWith("_CANCEL", StringComparison.Ordinal);
                // R4/§2.4: очередь Cancel после терминального Save-ACK не
                // флашится до GET-результата (GET a=0 — cancel сброшен).
                if (!terminalAttempt && session.CancelQueued && session.ConfirmedAttempt != 0)
                {
                    string queuedOp = session.CancelOp;
                    bool queuedGas = session.CancelIsGas;
                    session.CancelQueued = false;
                    SendChange(CalibrationAttemptCommand(queuedOp, queuedGas));
                    return;
                }
            }
            ShowCommandResult(error ? line : "", error);
            // Ошибка (ERR flash, несовпадение, потеря связи) отменяет применение
            // пресета: неподтверждённый пресет не сохраняется. GET читает
            // фактическую конфигурацию для отображения, но PendingPreset уже
            // сброшен, поэтому ApplyTelemetry не сохранит пресет на диск.
            if (error) connection.PendingPreset = null;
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
                session.GetAttempts = 0;
                // После калибровочной команды подтверждение — адресный GET:
                // Preview и исход Save подтверждаются только им (§2.4).
                if (matchedOp != null && IsCalibrationOp(matchedOp))
                    SendAddressedGet(session, terminalAttempt ? 0 : session.ConfirmedAttempt);
                else
                    SendGetWithTimeout(session);
            }
        }
        else if (session.State == LinkState.Refreshing && error)
        {
            // R4: plain ERR при живом адресном GET игнорируется (GET ERR — выше).
            if (session.HasPendingGet || session.HasPending) return;
            // Ошибка во время ожидания GET-подтверждения отменяет применение пресета.
            connection.PendingPreset = null;
            session.State = LinkState.Ready;
            ShowCommandResult(line, true);
            SetDeviceEditing();
            ResumeOwnerRepaint();
        }
    }

    // ============================================================
    //  E9.1: Вспомогательные методы для калибровки
    // ============================================================

    void UpdateCalibrationDialog(Connection session, bool isGas, bool zeroKind, string phase, int stage, int total, int percent, bool stable, int range, int hold, string attempt, uint attemptId, string rejectReason)
    {
        PostToUi(() =>
        {
            // R4/M4: повторная сверка сеанса, попытки, канала и вида в UI-callback.
            if (session == null || session != connection || session.ConfirmedAttempt != attemptId) return;
            if (zeroKind != session.AttemptKindZero) return;
            if (isGas)
            {
                if (zeroKind)
                {
                    if (calZeroDialogG != null && !calZeroDialogG.IsDisposed)
                        calZeroDialogG.UpdateProgress(phase, stage, total, percent, stable, range, hold, attempt, rejectReason);
                }
                else if (calMaxDialogG != null && !calMaxDialogG.IsDisposed)
                    calMaxDialogG.UpdateProgress(phase, stage, total, percent, stable, range, hold, attempt, rejectReason);
            }
            else if (zeroKind)
            {
                if (calZeroDialogB != null && !calZeroDialogB.IsDisposed)
                    calZeroDialogB.UpdateProgress(phase, stage, total, percent, stable, range, hold, attempt, rejectReason);
            }
            else if (calMaxDialogB != null && !calMaxDialogB.IsDisposed)
                calMaxDialogB.UpdateProgress(phase, stage, total, percent, stable, range, hold, attempt, rejectReason);
        });
    }

    void ShowCalibrationCandidate(Connection session, bool isGas, bool zeroKind, int candidateZero, int candidateSpan, uint attemptId)
    {
        PostToUi(() =>
        {
            if (session == null || session != connection || session.ConfirmedAttempt != attemptId) return;
            if (zeroKind != session.AttemptKindZero) return;
            if (isGas)
            {
                if (zeroKind)
                {
                    if (calZeroDialogG != null && !calZeroDialogG.IsDisposed)
                        calZeroDialogG.ShowCandidate(candidateZero, candidateSpan, attemptId);
                }
                else if (calMaxDialogG != null && !calMaxDialogG.IsDisposed)
                    calMaxDialogG.ShowCandidate(candidateZero, candidateSpan, attemptId);
            }
            else if (zeroKind)
            {
                if (calZeroDialogB != null && !calZeroDialogB.IsDisposed)
                    calZeroDialogB.ShowCandidate(candidateZero, candidateSpan, attemptId);
            }
            else if (calMaxDialogB != null && !calMaxDialogB.IsDisposed)
                calMaxDialogB.ShowCandidate(candidateZero, candidateSpan, attemptId);
        });
    }

    void ShowCalibrationError(string errorLine)
    {
        PostToUi(() =>
        {
            // Ошибка калибровки адресуется каналу, если прошивка его указала
            // (E14.2: поле ch=; прежний формат — суффикс канала).
            bool gas = errorLine.IndexOf(" ch=T", StringComparison.Ordinal) >= 0 ||
                       errorLine.EndsWith(" T", StringComparison.Ordinal);
            bool brake = errorLine.IndexOf(" ch=B", StringComparison.Ordinal) >= 0 ||
                         errorLine.EndsWith(" B", StringComparison.Ordinal);
            if (gas || (!gas && !brake))
            {
                if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) { calMaxDialogG.ShowError(errorLine); return; }
                if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) { calZeroDialogG.ShowError(errorLine); return; }
            }
            if (brake || (!gas && !brake))
            {
                if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) { calMaxDialogB.ShowError(errorLine); return; }
                if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) { calZeroDialogB.ShowError(errorLine); return; }
            }
            if (gas)
            {
                if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) calMaxDialogB.ShowError(errorLine);
                else if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) calZeroDialogB.ShowError(errorLine);
            }
            else if (brake)
            {
                if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) calMaxDialogG.ShowError(errorLine);
                else if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) calZeroDialogG.ShowError(errorLine);
            }
        });
    }

    // E14.2 (§2.4): адресные команды калибровки. q выделяется из монотонного
    // счётчика процесса; регистрация ожидающего запроса — в SendChange.
    string CalibrationStartCommand(bool zeroKind, bool isGas)
    {
        uint q = NextQ();
        if (q == 0) return "PING";
        string cmd = zeroKind ? "CAL0_START " : "CALMAX_START ";
        cmd += isGas ? "T" : "B";
        if (!zeroKind) cmd += isGas ? " MULTI" : " SINGLE";
        return cmd + " q=" + q;
    }

    string CalibrationAttemptCommand(string op, bool isGas)
    {
        uint q = NextQ();
        if (q == 0) return "PING";
        uint a = connection != null ? connection.ConfirmedAttempt : 0;
        return op + " " + (isGas ? "T" : "B") + " a=" + a + " q=" + q;
    }

    // E9.1 (C-01): CAL_SAVE получает ожидаемые значения в СОХРАНЁННЫХ
    // координатах, а не эффективный Preview из CAL*_CANDIDATE/COMMIT.
    // E14.2 (§2.2): выбор нуля — по биту known именно этой педали; первый
    // ZERO сохраняет заводской span канала.
    string CalibrationSaveCommand(bool zeroKind, bool isGas, int candidateZero, int candidateSpan)
    {
        int channelBit = isGas ? 2 : 1;
        // H4 (reaudit): baseline — снимок на START; будущий payload его не подменяет.
        if (hasStartBaseline && startBaselineGas == isGas)
        {
            saveBaselineGen = startBaselineGen;
            saveBaselineKnown = startBaselineKnown;
            saveBaselineMaxKnown = startBaselineMaxKnown;
            saveBaselineSavedVal = startBaselineSavedVal;
            saveBaselineSelfZ = startBaselineSelfZ;
            saveBaselineSelfS = startBaselineSelfS;
            saveBaselineOtherZ = startBaselineOtherZ;
            saveBaselineOtherS = startBaselineOtherS;
        }
        else
        {
            // Прямой вызов без START (тесты/стенды): baseline — текущий снимок.
            saveBaselineGen = genVal;
            saveBaselineKnown = knownMask;
            saveBaselineMaxKnown = maxKnownMask;
            saveBaselineSavedVal = savedVal;
            saveBaselineSelfZ = isGas ? szT : szB;
            saveBaselineSelfS = isGas ? ssT : ssB;
            saveBaselineOtherZ = isGas ? szB : szT;
            saveBaselineOtherS = isGas ? ssB : ssT;
        }
        bool channelKnown = (saveBaselineKnown & channelBit) != 0;
        if (hasCommitExpected && commitExpectedGas == isGas)
        {
            // H4: ACK sz/ss — будущая saved-пара CAL_SAVE как есть (expectedZ/S прошивки).
            saveExpectedZ = commitExpectedSz;
            saveExpectedS = commitExpectedSs;
        }
        else
        {
            int savedZero = saveBaselineSelfZ;
            int savedSpan = saveBaselineSelfS;
            int effectiveZero = isGas ? zeroT : zeroB;
            int topWork = candidateZero + candidateSpan;
            int factorySpan = isGas ? 450000 : 1500000;
            if (zeroKind)
            {
                saveExpectedZ = candidateZero;
                saveExpectedS = channelKnown ? savedZero + savedSpan - candidateZero : factorySpan;
            }
            else
            {
                saveExpectedZ = channelKnown ? savedZero : effectiveZero;
                saveExpectedS = topWork - saveExpectedZ;
            }
        }
        // Идемпотентность — по baseline на START: идентичный будущей паре payload
        // (своя пара + флаги) не пишет новую запись; иначе gen+1 с wrap.
        int flagsAfter = zeroKind ? saveBaselineMaxKnown : (saveBaselineMaxKnown | channelBit);
        bool identicalPayload = saveBaselineSavedVal == 1 &&
                                saveBaselineSelfZ == saveExpectedZ &&
                                saveBaselineSelfS == saveExpectedS &&
                                flagsAfter == saveBaselineMaxKnown &&
                                channelKnown;
        saveExpectedGen = identicalPayload ? saveBaselineGen : ((saveBaselineGen + 1) & 0xFFFF);
        saveKindZero = zeroKind;
        uint q = NextQ();
        if (q == 0) return "PING";
        uint attemptA = connection != null ? connection.ConfirmedAttempt : 0;
        savePending = true;
        savePendingGas = isGas;
        ExchangeLog.Event("CAL_SAVE " + (isGas ? "T" : "B") + " z=" + saveExpectedZ + " s=" + saveExpectedS +
            " cs=" + csVal + " saved=" + savedCalExists + " sz=" + saveBaselineSelfZ + " ss=" + saveBaselineSelfS +
            " candZ=" + candidateZero + " candS=" + candidateSpan +
            " gen=" + saveExpectedGen + " maxknown=" + flagsAfter);
        return "CAL_SAVE " + (isGas ? "T" : "B") + " " + saveExpectedZ + " " + saveExpectedS +
               " a=" + attemptA + " q=" + q;
    }

    // Подтверждение сохранения — только по GET: cs перешёл из 2 в 1 и
    // сохранённый снимок поразрядно совпал с ожидаемым (план 7.2).
    void VerifyCalibrationSave()
    {
        if (!savePending) return;
        int actualZero = savePendingGas ? szT : szB;
        int actualSpan = savePendingGas ? ssT : ssB;
        int channelBit = savePendingGas ? 2 : 1;
        int otherBit = savePendingGas ? 1 : 2;
        // E14.2 (§2.2 п.5): успех — только совпавший адресный GET: точные
        // saved-координаты, ожидаемое gen, flash=0, saved=1, бит known
        // выбранной педали и требуемая маска maxknown (MAX: бит канала = 1;
        // ZERO: обе маски как в baseline; другой бит всегда как в baseline).
        bool maxMaskOk = ((maxKnownMask & otherBit) == (saveBaselineMaxKnown & otherBit)) &&
                         (saveKindZero
                             ? ((maxKnownMask & channelBit) == (saveBaselineMaxKnown & channelBit))
                             : ((maxKnownMask & channelBit) == channelBit));
        // R4: вторая педаль целиком равна baseline; выбранная пара — expected
        // из COMMIT ACK/Save; gen — с wrap (уже в saveExpectedGen).
        int actualOtherZ = savePendingGas ? szB : szT;
        int actualOtherS = savePendingGas ? ssB : ssT;
        bool neighborOk = actualOtherZ == saveBaselineOtherZ && actualOtherS == saveBaselineOtherS;
        // H4: обе маски known полностью — бит канала установлен, соседний бит
        // и прочие биты равны baseline на START (подменённый knownT не проходит).
        bool knownOk = knownMask == (saveBaselineKnown | channelBit);
        bool saved = csVal == 1 && savedVal == 1 && flashVal == 0 &&
                     genVal == saveExpectedGen &&
                     knownOk && maxMaskOk && neighborOk &&
                     actualZero == saveExpectedZ && actualSpan == saveExpectedS;
        // R4: доказанный отказ — GET полностью равен прежнему saved-снимку
        // (обе пары, gen, known/maxknown, saved/flash); одного flash=0/gen мало.
        bool provenRefused = !saved && savedVal == saveBaselineSavedVal && flashVal == 0 &&
                             genVal == saveBaselineGen &&
                             knownMask == saveBaselineKnown &&
                             maxKnownMask == saveBaselineMaxKnown &&
                             actualZero == saveBaselineSelfZ && actualSpan == saveBaselineSelfS &&
                             actualOtherZ == saveBaselineOtherZ && actualOtherS == saveBaselineOtherS &&
                             csVal == 1;
        savePending = false;
        ExchangeLog.Event("VERIFY_SAVE saved=" + saved + " provenRefused=" + provenRefused + " cs=" + csVal + " actualZ=" + actualZero +
            " actualS=" + actualSpan + " expectedZ=" + saveExpectedZ + " expectedS=" + saveExpectedS +
            " gen=" + genVal + " expectedGen=" + saveExpectedGen + " flash=" + flashVal +
            " known=" + knownMask + " maxknown=" + maxKnownMask);
        if (savePendingGas)
        {
            if (provenRefused)
            {
                if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) calMaxDialogG.ShowSaveRefusedProven();
                if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) calZeroDialogG.ShowSaveRefusedProven();
            }
            else
            {
                if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) calMaxDialogG.ShowSaveResult(saved);
                if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) calZeroDialogG.ShowSaveResult(saved);
            }
        }
        else if (provenRefused)
        {
            if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) calMaxDialogB.ShowSaveRefusedProven();
            if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) calZeroDialogB.ShowSaveRefusedProven();
        }
        else
        {
            if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) calMaxDialogB.ShowSaveResult(saved);
            if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) calZeroDialogB.ShowSaveResult(saved);
        }
    }

    // R4/M4: START/RETRY переводят диалог в Collecting только по ACK.
    void ConfirmCalibrationStarted(Connection session, string op, char ch, uint attemptId)
    {
        bool zeroKind = op.StartsWith("CAL0_", StringComparison.Ordinal);
        PostToUi(() =>
        {
            if (session == null || session != connection || session.ConfirmedAttempt != attemptId) return;
            if (ch == 'T')
            {
                if (zeroKind) { if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) calZeroDialogG.ConfirmStarted(); }
                else if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) calMaxDialogG.ConfirmStarted();
            }
            else if (ch == 'B')
            {
                if (zeroKind) { if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) calZeroDialogB.ConfirmStarted(); }
                else if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) calMaxDialogB.ConfirmStarted();
            }
        });
    }

    // E9.1: после подтверждённого перехода в Preview (COMMIT принят,
    // полный GET показывает cs=2) открываем сохранение/повтор/отмену.
    // R4: Preview — только при совпадении адресного GET с COMMIT ACK.
    void ConfirmCalibrationPreview(int effZeroB, int effSpanB, int effZeroT, int effSpanT)
    {
        if (csVal != 2) return;
        // Гейт ACK↔GET оцениваем только для диалога, ждущего Preview (Committing).
        bool anyAwaiting =
            (calZeroDialogB != null && !calZeroDialogB.IsDisposed && calZeroDialogB.AwaitingPreview) ||
            (calZeroDialogG != null && !calZeroDialogG.IsDisposed && calZeroDialogG.AwaitingPreview) ||
            (calMaxDialogB != null && !calMaxDialogB.IsDisposed && calMaxDialogB.AwaitingPreview) ||
            (calMaxDialogG != null && !calMaxDialogG.IsDisposed && calMaxDialogG.AwaitingPreview);
        if (!anyAwaiting) return;
        if (!hasCommitExpected) return;  // без подтверждённого COMMIT ACK Save запрещён
        int ez = commitExpectedGas ? effZeroT : effZeroB;
        int es = commitExpectedGas ? effSpanT : effSpanB;
        // H4: ACK z/s — effective Preview; ACK sz/ss — будущая saved-пара и с
        // прежней saved-парой в Preview DATA не сравниваются (только с будущим Save).
        if (ez != commitExpectedZ || es != commitExpectedS)
        {
            hasCommitExpected = false;
            ExchangeLog.Event("CAL_COMMIT_GET_MISMATCH ez=" + ez + " es=" + es +
                " ackZ=" + commitExpectedZ + " ackS=" + commitExpectedS);
            ShowCalibrationError("ERR cal stale ch=" + (commitExpectedGas ? "T" : "B"));
            return;
        }
        if (calZeroDialogB != null && !calZeroDialogB.IsDisposed && calZeroDialogB.AwaitingPreview) calZeroDialogB.ShowPreview();
        if (calZeroDialogG != null && !calZeroDialogG.IsDisposed && calZeroDialogG.AwaitingPreview) calZeroDialogG.ShowPreview();
        if (calMaxDialogB != null && !calMaxDialogB.IsDisposed && calMaxDialogB.AwaitingPreview) calMaxDialogB.ShowPreview();
        if (calMaxDialogG != null && !calMaxDialogG.IsDisposed && calMaxDialogG.AwaitingPreview) calMaxDialogG.ShowPreview();
    }

    void CloseCalibrationDialogs()
    {
        CloseCalibrationForm(calZeroDialogB); calZeroDialogB = null;
        CloseCalibrationForm(calZeroDialogG); calZeroDialogG = null;
        CloseCalibrationForm(calMaxDialogB); calMaxDialogB = null;
        CloseCalibrationForm(calMaxDialogG); calMaxDialogG = null;
        savePending = false;
        // Если владелец ждал восстановления baseline после отмены — показать
        // его в согласованном состоянии (потеря связи/ошибка/завершение).
        ResumeOwnerRepaint();
    }

    static void CloseCalibrationForm(Form dialog)
    {
        if (dialog == null || dialog.IsDisposed) return;
        // E9.1: при потере связи отмену в прошивку не шлём — сессия уже
        // мертва, а прошивка сама сделает безопасный rollback по heartbeat.
        if (dialog is CalibrateZeroDialog) ((CalibrateZeroDialog)dialog).SuppressCancel = true;
        else if (dialog is CalibrateMaxDialog) ((CalibrateMaxDialog)dialog).SuppressCancel = true;
        try { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); }
        catch (InvalidOperationException) { }
    }

    // Ссылки на открытые диалоги калибровки
    CalibrateZeroDialog calZeroDialogB, calZeroDialogG;
    CalibrateMaxDialog calMaxDialogB, calMaxDialogG;

    void ShowCalibrateZeroDialog(bool isGas)
    {
        if (!CanEditDevice) return;
        if (!calApiSupported)
        {
            ShowCommandResult("Калибровка недоступна: требуется прошивка с поддержкой cal API", true);
            return;
        }
        if (csVal == 2)
        {
            ShowCommandResult("Калибровка уже выполняется", true);
            return;
        }

        if (isGas)
        {
            if (calZeroDialogG != null && !calZeroDialogG.IsDisposed) { calZeroDialogG.Activate(); return; }
            calZeroDialogG = new CalibrateZeroDialog(this, true);
            calZeroDialogG.FormClosed += (s, e) => { calZeroDialogG = null; UpdateCalibrationButtons(); };
            UpdateCalibrationButtons();
            this.ShowOwnedDialog(calZeroDialogG);
        }
        else
        {
            if (calZeroDialogB != null && !calZeroDialogB.IsDisposed) { calZeroDialogB.Activate(); return; }
            calZeroDialogB = new CalibrateZeroDialog(this, false);
            calZeroDialogB.FormClosed += (s, e) => { calZeroDialogB = null; UpdateCalibrationButtons(); };
            UpdateCalibrationButtons();
            this.ShowOwnedDialog(calZeroDialogB);
        }
        UpdateCalibrationButtons();
    }

    void ShowCalibrateMaxDialog(bool isGas)
    {
        if (!CanEditDevice) return;
        if (!calApiSupported)
        {
            ShowCommandResult("Калибровка недоступна: требуется прошивка с поддержкой cal API", true);
            return;
        }
        if (csVal == 2)
        {
            ShowCommandResult("Калибровка уже выполняется", true);
            return;
        }

        if (isGas)
        {
            if (calMaxDialogG != null && !calMaxDialogG.IsDisposed) { calMaxDialogG.Activate(); return; }
            calMaxDialogG = new CalibrateMaxDialog(this, true);
            calMaxDialogG.FormClosed += (s, e) => { calMaxDialogG = null; UpdateCalibrationButtons(); };
            UpdateCalibrationButtons();
            this.ShowOwnedDialog(calMaxDialogG);
        }
        else
        {
            if (calMaxDialogB != null && !calMaxDialogB.IsDisposed) { calMaxDialogB.Activate(); return; }
            calMaxDialogB = new CalibrateMaxDialog(this, false);
            calMaxDialogB.FormClosed += (s, e) => { calMaxDialogB = null; UpdateCalibrationButtons(); };
            UpdateCalibrationButtons();
            this.ShowOwnedDialog(calMaxDialogB);
        }
        UpdateCalibrationButtons();
    }

    void UpdateCalibrationButtons()
    {
        bool busy = (calZeroDialogB != null && !calZeroDialogB.IsDisposed) ||
                    (calZeroDialogG != null && !calZeroDialogG.IsDisposed) ||
                    (calMaxDialogB != null && !calMaxDialogB.IsDisposed) ||
                    (calMaxDialogG != null && !calMaxDialogG.IsDisposed);
        // E14.2 (§2.3/CAL-01): доступность — по calapi полного совместимого
        // DATA и валидности своего канала, а не по cs (cs=0 при пустом журнале
        // означает «нет записи», а не «нет API»).
        bool noCalSupport = !calApiSupported;
        bool activeCal = csVal == 2;
        bool available = DeviceControlsAvailable;

        if (cal0B != null) cal0B.Enabled = available && !busy && !noCalSupport && !activeCal && validB;
        if (cal0G != null) cal0G.Enabled = available && !busy && !noCalSupport && !activeCal && validT;
        if (calMaxB != null) calMaxB.Enabled = available && !busy && !noCalSupport && !activeCal && validB;
        if (calMaxG != null) calMaxG.Enabled = available && !busy && !noCalSupport && !activeCal && validT;

        // Блокируем все кнопки записи при активной калибровке
        if (activeCal)
        {
            foreach (Control c in deviceControls)
                if (c is Button) c.Enabled = false;
        }
    }

    // M-03: ReadFields не должен молча перезаписывать дублирующиеся ключи.
    // Возвращает null при обнаружении дубликата обязательного поля.
    static Dictionary<string, string> ReadFields(string payload)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in payload.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq <= 0) continue;
            string key = token.Substring(0, eq);
            string value = token.Substring(eq + 1);
            if (fields.ContainsKey(key)) return null;  // дублирующееся поле
            fields[key] = value;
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

    // E14.2: беззнаковые поля (rev/q/a) во всём uint32-диапазоне, только цифры.
    static bool TryParseUintField(Dictionary<string, string> fields, string key, out uint value)
    {
        value = 0;
        string text;
        return fields.TryGetValue(key, out text) &&
            uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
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

    bool ApplyTelemetry(Dictionary<string, string> fields, bool full, bool allowCalibrationConfirm = true)
    {
        PedalState brake, throttle;
        if (!TryPedal(fields, "B", full, out brake) || !TryPedal(fields, "T", full, out throttle)) return false;

        // E14.2 (§2.1): полный снимок валидируется целиком ДО изменения
        // состояния UI. Отсутствующее/битое поле — ошибка формата (false).
        int cs = 0, calapi = 0, saved = 0, known = 0, maxknown = 0, gen = 0, flash = 0;
        uint rev = 0;
        int nszB = 0, nssB = 0, nszT = 0, nssT = 0;
        if (full)
        {
            if (!TryField(fields, "cs", 0, 2, out cs) ||
                !TryField(fields, "calapi", 1, 1, out calapi) ||
                !TryField(fields, "saved", 0, 1, out saved) ||
                !TryField(fields, "known", 0, 3, out known) ||
                !TryField(fields, "maxknown", 0, 3, out maxknown) ||
                !TryField(fields, "gen", 0, 65535, out gen) ||
                !TryField(fields, "flash", 0, 1, out flash) ||
                !TryParseUintField(fields, "rev", out rev) ||
                (saved == 0 && (known != 0 || maxknown != 0)) ||
                !TryField(fields, "szB", -7999999, 7999999, out nszB) ||
                !TryField(fields, "ssB", 1000, 10000000, out nssB) ||
                !TryField(fields, "szT", -7999999, 7999999, out nszT) ||
                !TryField(fields, "ssT", 1000, 10000000, out nssT))
                return false;
            // R5: достижимые суммы обеих пар и согласованность cs/saved/gen.
            long topB = (long)brake.Zero + brake.Span;
            long topT = (long)throttle.Zero + throttle.Span;
            long topSB = (long)nszB + nssB;
            long topST = (long)nszT + nssT;
            const long rawLimit = 8000000;
            if (!(topB > -rawLimit && topB < rawLimit && topT > -rawLimit && topT < rawLimit &&
                  topSB > -rawLimit && topSB < rawLimit && topST > -rawLimit && topST < rawLimit) ||
                (cs == 0 && saved == 1) || (cs == 1 && saved == 0) ||
                (saved == 0 && gen != 0))
                return false;
            // M5 (reaudit): сохранённые пары обязаны быть в точности заводской базой.
            if (saved == 0 && !(nszB == 0 && nssB == 1500000 && nszT == 0 && nssT == 450000))
                return false;
            // H5/M5: целостность адресной пары во всех полных DATA (и фоновых):
            // q и a — оба или ни одного, оба uint.
            bool hasQ = fields.ContainsKey("q"), hasA = fields.ContainsKey("a");
            uint qaTmp;
            if (hasQ != hasA) return false;
            if (hasQ && (!TryParseUintField(fields, "q", out qaTmp) || !TryParseUintField(fields, "a", out qaTmp)))
                return false;
        }
        if (full) compatibleTelemetryReceived = true;

        // E9.1/E14.2: калибровочные поля снимка
        if (full)
        {
            csVal = cs;
            savedVal = saved;
            knownMask = known;
            maxKnownMask = maxknown;
            genVal = gen;
            flashVal = flash;
            revVal = rev;
            calApiSupported = true;
            savedCalExists = saved == 1;
            szB = nszB; ssB = nssB; szT = nszT; ssT = nssT;
        }
        if (full && allowCalibrationConfirm) VerifyCalibrationSave();
        if (full && allowCalibrationConfirm) ConfirmCalibrationPreview(brake.Zero, brake.Span, throttle.Zero, throttle.Span);

        rawBVal = brake.Raw; axisBVal = brake.Axis; zeroB = brake.Zero; validB = brake.Valid == 1;
        rawTVal = throttle.Raw; axisTVal = throttle.Axis; zeroT = throttle.Zero; validT = throttle.Valid == 1;

        // E9.1: обновление превью в диалогах калибровки
        if (calZeroDialogB != null && !calZeroDialogB.IsDisposed)
            calZeroDialogB.UpdatePreview(axisBVal);
        if (calZeroDialogG != null && !calZeroDialogG.IsDisposed)
            calZeroDialogG.UpdatePreview(axisTVal);
        if (calMaxDialogB != null && !calMaxDialogB.IsDisposed)
            calMaxDialogB.UpdatePreview(axisBVal);
        if (calMaxDialogG != null && !calMaxDialogG.IsDisposed)
            calMaxDialogG.UpdatePreview(axisTVal);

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
            UpdatePresetControls();
            if (brakeChanged) InvalidateCurve(false, brakePointsChanged);
            if (throttleChanged) InvalidateCurve(true, throttlePointsChanged);
        }

        // M-04: сохранить выбор пресета на диск только после получения полного
        // корректного DATA (full == true), подтверждающего совпадение всех 9 точек
        // и режима UserCurve. Обычный STREAM (full == false) не подтверждает
        // применение пресета.
        var pending = connection.PendingPreset;
        if (pending != null && full && pending.Session == connection)
        {
            bool pointsMatch = true;
            int[] pedalPoints = pending.IsGas ? throttle.Points : brake.Points;
            int pedalCurve = pending.IsGas ? throttle.Curve : brake.Curve;
            for (int i = 0; i < PointCount; i++)
            {
                if (pedalPoints[i] != pending.RequestedPoints[i])
                {
                    pointsMatch = false;
                    break;
                }
            }
            bool curveMatch = (pedalCurve == pending.ExpectedCurve);

            if (pointsMatch && curveMatch)
            {
                var store = pending.IsGas ? throttlePresets : brakePresets;
                SavePresetsToDisk(store, store.Items, pending.PresetName);
                // Выбор пресета в store.Selected обновился только сейчас, а
                // SyncPresetSelection выше отработал по прежнему значению и
                // сбросил комбобокс в «Новый пресет». Повторная синхронизация
                // показывает фактически применённый пресет.
                SyncPresetSelection(pending.IsGas);
            }
            // При несовпадении конфигурации или ошибке — не сохраняем.
            // После переподключения источником истины является фактическая
            // конфигурация контроллера.
            connection.PendingPreset = null;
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

    // M-03: строгий формат версии протокола (цифры и точки, минимум одна точка,
    // нет ведущей/завершающей точки, нет двух точек подряд).
    // Значения ".", "1..1", "1.", "..." — недопустимы, обрабатываются как ошибка формата.
    static bool IsValidVersion(string version)
    {
        if (string.IsNullOrEmpty(version)) return false;
        if (!version.Contains(".")) return false;
        if (version[0] == '.' || version[version.Length - 1] == '.') return false;
        bool prevDot = false;
        foreach (char c in version)
        {
            if (c == '.')
            {
                if (prevDot) return false;
                prevDot = true;
            }
            else if (!char.IsDigit(c))
            {
                return false;
            }
            else
            {
                prevDot = false;
            }
        }
        return true;
    }

    void ShowFirmwareVersion(string version)
    {
        firmwareLbl.Text = "Прошивка: " + (string.IsNullOrEmpty(version) ? "—" : "v" + version);
        toolTips.SetToolTip(firmwareLbl, version);
    }

    const float CurvePointRadius = 8f;
    const float CurvePointOutline = 2.2f;
    const float CurveMarkerRadius = 8f;

    static readonly float GraphDpi = ReadSystemDpi();

    static float ReadSystemDpi()
    {
        using (var graphics = Graphics.FromHwnd(IntPtr.Zero))
            return graphics.DpiX;
    }

    static Padding PlotMargins(PictureBox box)
    {
        int pointClearance = (int)Math.Ceiling(Scaled(GraphDpi, CurveMarkerRadius + 1));
        int left = TextRenderer.MeasureText("100%", box.Font).Width + pointClearance;
        int right = Math.Max(pointClearance, left / 2);
        int top = Math.Max(pointClearance, box.Font.Height / 2 + Pixels(GraphDpi, 2));
        int bottom = box.Font.Height + pointClearance + Pixels(GraphDpi, 2);
        return new Padding(left, top, right, bottom);
    }

    static Rectangle PlotArea(PictureBox box)
    {
        Padding m = PlotMargins(box);
        return Rectangle.FromLTRB(m.Left, m.Top, box.ClientSize.Width - m.Right,
            box.ClientSize.Height - m.Bottom);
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
        // E9.4: пресеты (ID 1..3) и Custom (ID 4) рисуются по 9 узлам; Linear — формулой.
        bool nine = curveType == UserCurve || (curveType >= 1 && curveType <= 3);
        int[] custom = curveType == UserCurve ? (isGas ? customG : customB) : PresetPoints(isGas, curveType);
        var pts = new PointF[nine ? PointCount + 1 : steps + 1];
        if (nine)
        {
            for (int i = 0; i < PointCount; i++)
                pts[i + 1] = CurveNode(i, custom[i], dz, plot);
            // DZ-участок: горизонталь на Y[0] (для пресетов Y[0]=0), без ложной (dz,0).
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
                int selected = isGas ? selectedPointG : selectedPointB;
                for (int i = 1; i < pts.Length; i++)
                {
                    float px = pts[i].X, py = pts[i].Y;
                    FillDot(g, fill, pts[i], radius);
                    g.DrawEllipse(outline, px - radius, py - radius, 2 * radius, 2 * radius);
                    if (i - 1 == selected)
                    {
                        float ring = radius + Scaled(GraphDpi, 3f);
                        using (var selectedPen = new Pen(Fg, Scaled(GraphDpi, 2.2f)))
                            g.DrawEllipse(selectedPen, px - ring, py - ring, 2 * ring, 2 * ring);
                    }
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
        float bestDist = Scaled(GraphDpi, CurvePointRadius + 8);
        for (int i = 0; i < PointCount; i++)
        {
            PointF point = CurveNode(i, custom[i], dz, plot);
            float dx = e.X - point.X;
            float dy = e.Y - point.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        if (isGas) selectedPointG = best; else selectedPointB = best;
        if (best >= 0)
        {
            dragIndex = best;
            dragOriginal = custom[best];
            dragStartY = e.Y;
            dragIsGas = isGas;
            box.Capture = true;
            box.Focus();
            UpdateCurveMarkers();
        }
        InvalidateCurve(isGas, false);
    }

    void OnCurveKeyDown(KeyEventArgs e, bool isGas)
    {
        if (e == null || !CanEditDevice || ApplyPending || dragIndex >= 0 ||
            (isGas ? curveGCombo.SelectedIndex : curveBCombo.SelectedIndex) != UserCurve) return;
        int index = isGas ? selectedPointG : selectedPointB;
        if (index < 0 || index >= PointCount) return;

        int[] custom = isGas ? customG : customB;
        int value;
        bool absolute = e.KeyCode == Keys.Home || e.KeyCode == Keys.End;
        if (absolute) value = e.KeyCode == Keys.Home ? 0 : AxisMax;
        else
        {
            int step = (e.Modifiers & Keys.Shift) != 0 ? AxisMax / 64 : 1;
            if (e.KeyCode == Keys.PageUp) step = AxisMax / 16;
            else if (e.KeyCode == Keys.PageDown) step = -AxisMax / 16;
            else if (e.KeyCode == Keys.Up) step = Math.Abs(step);
            else if (e.KeyCode == Keys.Down) step = -Math.Abs(step);
            else return;
            value = custom[index] + step;
        }
        value = Math.Max(0, Math.Min(AxisMax, value));
        if (value == custom[index]) return;
        int old = custom[index];
        custom[index] = value;
        if (!SendChange(SetCurveCommand(isGas, custom, UserCurve))) custom[index] = old;
        InvalidateCurve(isGas, true);
        e.Handled = true;
        e.SuppressKeyPress = true;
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
        if (custom[edited] != dragOriginal && !SendChange(SetCurveCommand(isGas, custom, UserCurve)))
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
