using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using RacingPedals.Diagnostics.Core;
using RacingPedals.Diagnostics.UI;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]
[assembly: AssemblyTitle("Racing Pedals Diagnostics")]
[assembly: AssemblyProduct("Racing Pedals Diagnostics")]

namespace RacingPedals.Diagnostics.UI
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--demo-screenshot")
            {
                if (args.Length < 2)
                {
                    Console.WriteLine("Usage: Diagnostics.exe --demo-screenshot <file.png> [width] [height]");
                    return;
                }
                int w = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1280;
                int h = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 860;
                MakeScreenshot(args[1], w, h);
                return;
            }
            if (args.Length > 0 && args[0] == "--sample-csv")
            {
                if (args.Length < 2)
                {
                    Console.WriteLine("Usage: Diagnostics.exe --sample-csv <file.csv>");
                    return;
                }
                MakeSampleCsv(args[1]);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args.Length > 0 && args[0] == "--demo"));
        }

        static void MakeScreenshot(string path, int width, int height)
        {
            MainForm form = new MainForm(true, true);
            form.LoadSyntheticSnapshot(240);
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(0, 0);
            form.Size = new Size(Math.Max(960, width), Math.Max(680, height));
            form.Show();
            Application.DoEvents();
            form.Refresh();
            Application.DoEvents();
            using (Bitmap bitmap = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(bitmap, new Rectangle(0, 0, form.Width, form.Height));
                bitmap.Save(path, ImageFormat.Png);
            }
            form.Close();
        }

        static void MakeSampleCsv(string path)
        {
            DiagnosticsConfig config = SyntheticConfig();
            SessionInfo info = SessionInfo.Create("SYNTHETIC", true);
            CsvRecorder recorder = new CsvRecorder(path, info, config);
            recorder.Start();
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            List<string> lines = SyntheticFeed.Generate(300, 1, 1000, 6.25, 11, true);
            foreach (string line in lines)
            {
                DiagFrame frame;
                string error;
                if (!DiagParser.TryParse(line, out frame, out error)) continue;
                stats[ChannelUtil.Index(frame.Channel)].Process(frame, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                recorder.EnqueueFrame(frame);
            }
            for (int i = 0; i < 5; i++)
            {
                HostHidSample hid = new HostHidSample();
                hid.HostTicks = Stopwatch.GetTimestamp();
                hid.HostUtc = DateTime.UtcNow;
                hid.X = 100 + i * 40;
                hid.Y = 50 + i * 20;
                hid.Device = "SYNTHETIC";
                recorder.EnqueueHid(hid);
            }
            recorder.EnqueueEvent(new LogEvent("Синтетическая запись для примера"));
            recorder.Finish();
            Console.WriteLine("Frames: " + recorder.WrittenFrames + ", HID: " + recorder.WrittenHidSamples);
        }

        public static DiagnosticsConfig SyntheticConfig()
        {
            string data = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,8192,16384,24576,32768,40960,49152,57344,65535 customT=0,8192,16384,24576,32768,40960,49152,57344,65535" +
                " cs=1 calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 szB=0 ssB=2000 szT=0 ssT=2000 axmax=65535";
            DiagnosticsConfig config;
            string error;
            if (!DiagnosticsConfig.TryParse(data, out config, out error)) throw new InvalidOperationException(error);
            return config;
        }
    }

    // E13.3: абстракция диалога сохранения для интеграционных тестов реального
    // пути StartRecording (без реального GUI-диалога).
    public interface ISaveFileDialog
    {
        DialogResult ShowDialog(IWin32Window owner);
        string FileName { get; set; }
    }

    public sealed class SaveFileDialogAdapter : ISaveFileDialog, IDisposable
    {
        readonly SaveFileDialog dialog = new SaveFileDialog();
        public string FileName
        {
            get { return dialog.FileName; }
            set { dialog.FileName = value; }
        }
        public DialogResult ShowDialog(IWin32Window owner)
        {
            dialog.Filter = "CSV (*.csv)|*.csv";
            return dialog.ShowDialog(owner);
        }

        public void Dispose()
        {
            dialog.Dispose();
        }
    }

    public sealed class MainForm : Form
    {
        readonly ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
        readonly ChannelSeries[] series = { new ChannelSeries(PedalChannel.Brake), new ChannelSeries(PedalChannel.Throttle) };
        readonly SignalPlot[] plots = new SignalPlot[2];
        readonly CheckBox[][] lineChecks = new CheckBox[2][];
        readonly Label[] valueLabels = new Label[2];
        readonly Label[] statLabels = new Label[2];
        readonly ConcurrentQueue<DiagFrame> uiQueue = new ConcurrentQueue<DiagFrame>();
        readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer playbackTimer = new System.Windows.Forms.Timer();
        readonly ExerciseRunner exercise = new ExerciseRunner();
        readonly WinmmHidSource winmmHid = new WinmmHidSource();
        readonly ManualHidSource manualHid = new ManualHidSource();
        readonly string[] lastValueText = { "", "" };
        readonly string[] lastStatText = { "", "" };
        long lastStatsUpdateTicks;
        IHidSource activeHid;
        HostHidSample lastHid;

        DeviceSession session;
        TelemetryReader syntheticReader;
        MemoryTransport syntheticTransport;
        bool syntheticMode;
        DiagnosticsConfig config;
        SessionInfo sessionInfo;
        CsvRecorder recorder;
        readonly Stopwatch recordWatch = new Stopwatch();
        SessionData playbackData;
        int playbackIndex;
        bool playbackActive;
        long playbackBaseTicks; // E14.4 S4: Stopwatch-опора позиции в записанной шкале
        int sequenceIndex = -1;
        bool sequenceActive;

        // E13.3: идентичность подключения/конфигурации (Q5).
        // E14.4 S1: volatile — инвалидация гейта может происходить в reader-потоке
        // до постинга события в UI (DIA-01).
        volatile DeviceSession configSession;
        volatile int configEpoch = -1;
        int configRevision;
        // E14.4 S2: последнее принятое измерение (для гейта старта записи) и граница rev.
        const int SyntheticGenerationMarker = -2;
        long lastSampleHostTicks;
        uint lastSampleRev;
        int lastSampleGen;
        long lastAnyFrameHostTicks;
        long pendingRevStopRev = -1; // доступ только через Interlocked (volatile long недопустим)
        // E13.3: звук обратного отсчёта (M-01).
        readonly CountdownSignal countdownSignal = new CountdownSignal();
        IBeepPlayer beepPlayer = new ToneBeepPlayer();
        int beepEpoch;
        int beepBusy;
        BeepToken pendingBeep;
        bool pendingBeepValid;
        readonly object beepLock = new object();
        volatile int currentBeepPhase = (int)ExercisePhase.Idle;
        volatile int currentBeepAttempt;
        volatile int currentBeepSecond;
        // E13.3: индикатор REC (M-02).
        bool recVisible;
        string lastBlockReason;
        // E13.3 (M-03): предыдущее состояние визуала упражнения для условной перерисовки.
        int lastExPhase = -1;
        int lastExBar = -1;
        double lastExTarget = double.NaN;
        bool lastExActualHas;
        double lastExActual;
        string lastResultsSig;
        // E13.3: инжектируемый диалог сохранения (интеграционные тесты).
        Func<ISaveFileDialog> saveFileDialogFactory = () => new SaveFileDialogAdapter();

        ComboBox portCombo;
        Button connectBtn, diagOnBtn, diagOffBtn, refreshBtn;
        Label statusLbl, versionLbl, configLbl, recordTimerLbl, recordStatusLbl;
        Button recordToggleBtn, clearBtn, fitBtn, openBtn, playBtn;
        Panel recIndicator;
        ComboBox displayModeCombo, scaleModeCombo;
        ListBox logBox;
        ComboBox exerciseCombo, exerciseChannelCombo;
        NumericUpDown durationUp, targetUp, repsUp, countdownUp, toleranceUp;
        NumericUpDown startPctUp, endPctUp, releaseDurUp, holdDurUp, restDurUp;
        CheckBox practiceCheck, hintCheck, valueCheck;
        Label exercisePromptLbl, exerciseStateLbl, exerciseTargetLbl, exerciseInstructionLbl, exerciseSourceLbl;
        ProgressBar exerciseBar;
        Panel exerciseVisual;
        ListBox resultsBox;
        Button cancelExerciseBtn;
        Label hidValueLbl, hidHostTimeLbl, hidStatusLbl;
        Button hidStartBtn, hidStopBtn;

        public MainForm() : this(false, false) { }

        public MainForm(bool synthetic) : this(synthetic, false) { }

        public MainForm(bool synthetic, bool snapshot)
        {
            syntheticMode = synthetic;
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Racing Pedals Diagnostics 1.0.0";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1280, 860);
            MinimumSize = new Size(960, 680);
            Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            BuildUi();
            ApplyDisplayMode();
            uiTimer.Interval = 50;
            uiTimer.Tick += UiTimerTick;
            uiTimer.Start();
            playbackTimer.Interval = 12;
            playbackTimer.Tick += PlaybackTimerTick;
            FormClosing += OnFormClosing;
            exercise.StateChanged += text => Ui(() => { Log(text); UpdateExerciseUi(); });
            exercise.AttemptFinished += result => Ui(() =>
            {
                CsvRecorder rec = recorder;
                if (rec != null) rec.EnqueueEvent(new LogEvent(
                    "Попытка " + result.Index + (result.Practice ? " (тренировочная)" : " (зачётная)") +
                    ": " + (result.Success ? "успех" : "неуспех") +
                    ", ср.ошибка=" + result.MeanError.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%"));
            });
            if (synthetic)
            {
                config = Program.SyntheticConfig();
                sessionInfo = SessionInfo.Create("SYNTHETIC", true);
                UpdateConfigLabels();
                statusLbl.Text = snapshot ? "Синтетический снимок (без контроллера)" : "Синтетический поток 160 кадров/с";
                if (!snapshot) StartSyntheticStream();
            }
            else
            {
                statusLbl.Text = "Отключено";
                RefreshPorts();
            }
            UpdateChannelLabels();
            UpdateExerciseUi();
            SyncRecordingUi();
        }

        void BuildUi()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 4;
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 340f));
            Controls.Add(root);

            root.Controls.Add(BuildConnectionPanel(), 0, 0);
            root.Controls.Add(BuildChartsPanel(), 0, 1);
            root.Controls.Add(BuildToolbar(), 0, 2);
            root.Controls.Add(BuildBottom(), 0, 3);
        }

        Control BuildConnectionPanel()
        {
            TableLayoutPanel panel = new TableLayoutPanel();
            panel.Dock = DockStyle.Fill;
            panel.ColumnCount = 8;
            panel.RowCount = 3;
            panel.Padding = new Padding(8, 4, 8, 2);
            for (int i = 0; i < 8; i++)
                panel.ColumnStyles.Add(new ColumnStyle(i == 7 ? SizeType.Percent : SizeType.AutoSize,
                    i == 7 ? 100f : 0f));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            panel.Controls.Add(new Label { Text = "COM-порт", AutoSize = true, Padding = new Padding(0, 7, 0, 0) }, 0, 0);
            portCombo = new ComboBox { Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
            panel.Controls.Add(portCombo, 1, 0);
            refreshBtn = new Button { Text = "Обновить", Width = 95 };
            refreshBtn.Click += (s, e) => RefreshPorts();
            panel.Controls.Add(refreshBtn, 2, 0);
            connectBtn = new Button { Text = "Подключить", Width = 120 };
            connectBtn.Click += (s, e) => ToggleConnection();
            panel.Controls.Add(connectBtn, 3, 0);
            diagOnBtn = new Button { Text = "DIAG ON", Width = 100 };
            diagOnBtn.Click += (s, e) => { if (session != null) session.SendDiagCommand(true); else Log("Нет подключения"); };
            panel.Controls.Add(diagOnBtn, 4, 0);
            diagOffBtn = new Button { Text = "DIAG OFF", Width = 100 };
            diagOffBtn.Click += (s, e) => { if (session != null) session.SendDiagCommand(false); else Log("Нет подключения"); };
            panel.Controls.Add(diagOffBtn, 5, 0);
            Button getBtn = new Button { Text = "GET", Width = 70 };
            getBtn.Click += (s, e) => RequestConfig();
            panel.Controls.Add(getBtn, 6, 0);

            statusLbl = new Label { Text = "Отключено", AutoSize = false, Dock = DockStyle.Fill, Height = 22 };
            panel.Controls.Add(statusLbl, 0, 1);
            panel.SetColumnSpan(statusLbl, 8);
            versionLbl = new Label { Text = "Прошивка: —   Протокол: —", AutoSize = false, Dock = DockStyle.Fill, Height = 20 };
            panel.Controls.Add(versionLbl, 0, 2);
            panel.SetColumnSpan(versionLbl, 8);
            configLbl = new Label { Text = "Конфигурация: не получена", AutoSize = false, Dock = DockStyle.Fill, Height = 20 };
            panel.Controls.Add(configLbl, 0, 3);
            panel.SetColumnSpan(configLbl, 8);
            panel.RowCount = 4;
            return panel;
        }

        Control BuildChartsPanel()
        {
            TableLayoutPanel panel = new TableLayoutPanel();
            panel.Dock = DockStyle.Fill;
            panel.ColumnCount = 2;
            panel.RowCount = 1;
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            panel.Padding = new Padding(8, 2, 8, 2);
            panel.Controls.Add(BuildChannelPanel(PedalChannel.Brake), 0, 0);
            panel.Controls.Add(BuildChannelPanel(PedalChannel.Throttle), 1, 0);
            return panel;
        }

        Control BuildChannelPanel(PedalChannel channel)
        {
            int index = ChannelUtil.Index(channel);
            GroupBox group = new GroupBox { Text = ChannelUtil.Title(channel), Dock = DockStyle.Fill };
            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.RowCount = 4;
            layout.ColumnCount = 1;
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            SignalPlot plot = new SignalPlot { Dock = DockStyle.Fill, Series = series[index] };
            plots[index] = plot;
            layout.Controls.Add(plot, 0, 0);

            FlowLayoutPanel toggles = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
            string[] names = { "RAW", "Median", "Filtered", "HID" };
            lineChecks[index] = new CheckBox[4];
            for (int i = 0; i < 4; i++)
            {
                CheckBox check = new CheckBox { Text = names[i], Checked = true, AutoSize = true, Margin = new Padding(4, 2, 10, 0) };
                int line = i;
                check.CheckedChanged += (s, e) => { plot.VisibleLines[line] = check.Checked; plot.Invalidate(); };
                lineChecks[index][i] = check;
                toggles.Controls.Add(check);
            }
            layout.Controls.Add(toggles, 0, 1);

            valueLabels[index] = new Label
            {
                Text = "RAW —  MED —  FIL —  HID —",
                Dock = DockStyle.Fill,
                AutoSize = false,
                Height = 22,
                Margin = new Padding(2, 0, 2, 0),
                UseCompatibleTextRendering = false
            };
            statLabels[index] = new Label
            {
                Text = "seq —",
                Dock = DockStyle.Fill,
                AutoSize = false,
                Height = 70,
                Margin = new Padding(2, 0, 2, 2),
                UseCompatibleTextRendering = false
            };
            EnableDoubleBuffer(valueLabels[index]);
            EnableDoubleBuffer(statLabels[index]);
            EnableDoubleBuffer(layout);
            layout.Controls.Add(valueLabels[index], 0, 2);
            layout.Controls.Add(statLabels[index], 0, 3);
            group.Controls.Add(layout);
            return group;
        }

        Control BuildToolbar()
        {
            // E13.3 (rev.2): три строки без переноса; надписи рядом со списками.
            TableLayoutPanel panel = new TableLayoutPanel();
            panel.Dock = DockStyle.Fill;
            panel.AutoSize = true;
            panel.ColumnCount = 6;
            panel.RowCount = 3;
            panel.Padding = new Padding(8, 4, 8, 4);
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // Строка 1: запись | REC | таймер | Открыть CSV | Воспроизвести | статус/причина
            recordToggleBtn = new Button { Text = "Начать запись", Width = 150 };
            recordToggleBtn.Click += (s, e) => { if (recorder != null && recorder.IsActive) StopRecording(); else StartRecording(); };
            recIndicator = new Panel { Width = 52, Height = 22, Margin = new Padding(2, 7, 0, 0) };
            recIndicator.Paint += (s, e) => PaintRecIndicator(e.Graphics);
            recordTimerLbl = new Label { Text = "00:00.0", AutoSize = true, Padding = new Padding(6, 7, 6, 0) };
            openBtn = new Button { Text = "Открыть CSV", Width = 120 };
            openBtn.Click += (s, e) => OpenCsv();
            playBtn = new Button { Text = "Воспроизвести", Width = 130 };
            playBtn.Click += (s, e) => TogglePlayback();
            recordStatusLbl = new Label { Text = "", AutoSize = false, Dock = DockStyle.Fill, Height = 22, Padding = new Padding(0, 7, 0, 0) };
            panel.Controls.Add(recordToggleBtn, 0, 0);
            panel.Controls.Add(recIndicator, 1, 0);
            panel.Controls.Add(recordTimerLbl, 2, 0);
            panel.Controls.Add(openBtn, 3, 0);
            panel.Controls.Add(playBtn, 4, 0);
            panel.Controls.Add(recordStatusLbl, 5, 0);

            // Строка 2: Очистить | Вписать | Режим:[список] | Масштаб:[список]
            clearBtn = new Button { Text = "Очистить графики", Width = 145 };
            clearBtn.Click += (s, e) => ClearCharts();
            fitBtn = new Button { Text = "Вписать", Width = 90 };
            fitBtn.Click += (s, e) => { plots[0].Fit(); plots[1].Fit(); Log("Масштаб: полный диапазон"); };
            Label modeLbl = new Label { Text = "Режим:", AutoSize = true, Padding = new Padding(6, 7, 2, 0) };
            displayModeCombo = new ComboBox { Width = 150, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(2, 7, 2, 0) };
            displayModeCombo.Items.AddRange(new object[] { "Проценты (калибровка)", "Исходные значения (ADC/HID)" });
            displayModeCombo.SelectedIndex = 0;
            displayModeCombo.SelectedIndexChanged += (s, e) => ApplyDisplayMode();
            Label scaleLbl = new Label { Text = "Масштаб:", AutoSize = true, Padding = new Padding(6, 7, 2, 0) };
            scaleModeCombo = new ComboBox { Width = 120, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(2, 7, 2, 0) };
            scaleModeCombo.Items.AddRange(new object[] { "Авто", "Фикс. 0–100%" });
            scaleModeCombo.SelectedIndex = 0;
            scaleModeCombo.SelectedIndexChanged += (s, e) => ApplyDisplayMode();
            panel.Controls.Add(clearBtn, 0, 1);
            panel.Controls.Add(fitBtn, 1, 1);
            panel.Controls.Add(modeLbl, 2, 1);
            panel.Controls.Add(displayModeCombo, 3, 1);
            panel.Controls.Add(scaleLbl, 4, 1);
            panel.Controls.Add(scaleModeCombo, 5, 1);

            // Строка 3: компактная подсказка
            Label hint = new Label { Text = "Колесо — масштаб, перетаскивание — сдвиг, Shift+выделение — участок, двойной клик — вписать", AutoSize = true, Padding = new Padding(8, 4, 0, 0) };
            panel.Controls.Add(hint, 0, 2);
            panel.SetColumnSpan(hint, 6);
            return panel;
        }

        Control BuildBottom()
        {
            TabControl tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(BuildExerciseTab());
            tabs.TabPages.Add(BuildHidTab());
            TabPage logPage = new TabPage { Text = "Журнал" };
            logBox = new ListBox { Dock = DockStyle.Fill };
            logPage.Controls.Add(logBox);
            tabs.TabPages.Add(logPage);
            return tabs;
        }

        TabPage BuildExerciseTab()
        {
            TabPage page = new TabPage { Text = "Упражнения" };
            page.AutoScroll = true;
            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.AutoScroll = true;
            layout.ColumnCount = 2;
            layout.RowCount = 1;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58f));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42f));
            layout.Padding = new Padding(8);
            layout.MinimumSize = new Size(860, 250);

            TableLayoutPanel controls = new TableLayoutPanel();
            controls.Dock = DockStyle.Fill;
            controls.AutoSize = false;
            controls.ColumnCount = 4;
            controls.RowCount = 10;
            controls.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            controls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            controls.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            controls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            int row = 0;
            controls.Controls.Add(new Label { Text = "Упражнение", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            exerciseCombo = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(2) };
            foreach (ExerciseDefinition d in ExerciseDefinition.All()) exerciseCombo.Items.Add(d.Name);
            exerciseCombo.SelectedIndex = 0;
            exerciseCombo.SelectedIndexChanged += (s, e) => ApplyExerciseDefaults();
            controls.Controls.Add(exerciseCombo, 1, row);
            controls.Controls.Add(new Label { Text = "Канал", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            exerciseChannelCombo = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(2) };
            exerciseChannelCombo.Items.AddRange(new object[] { "Тормоз (B)", "Газ (T)" });
            exerciseChannelCombo.SelectedIndex = 0;
            controls.Controls.Add(exerciseChannelCombo, 3, row);
            row++;

            controls.Controls.Add(new Label { Text = "Длительность, с", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            durationUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 1, Maximum = 300, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            controls.Controls.Add(durationUp, 1, row);
            controls.Controls.Add(new Label { Text = "Цель, %", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            targetUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            controls.Controls.Add(targetUp, 3, row);
            row++;

            controls.Controls.Add(new Label { Text = "Начало, %", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            startPctUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            controls.Controls.Add(startPctUp, 1, row);
            controls.Controls.Add(new Label { Text = "Конец, %", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            endPctUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            controls.Controls.Add(endPctUp, 3, row);
            row++;

            controls.Controls.Add(new Label { Text = "Отпускание, с", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            releaseDurUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0.5m, Maximum = 300, Increment = 0.5m, DecimalPlaces = 1, Margin = new Padding(2) };
            controls.Controls.Add(releaseDurUp, 1, row);
            controls.Controls.Add(new Label { Text = "Удержание, с", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            holdDurUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 300, Increment = 0.5m, DecimalPlaces = 1, Margin = new Padding(2) };
            controls.Controls.Add(holdDurUp, 3, row);
            row++;

            controls.Controls.Add(new Label { Text = "Повторы", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            repsUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 1, Maximum = 100, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            controls.Controls.Add(repsUp, 1, row);
            controls.Controls.Add(new Label { Text = "Отсчёт, с", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            countdownUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 30, Increment = 1, DecimalPlaces = 0, Margin = new Padding(2) };
            countdownUp.Value = 3;
            controls.Controls.Add(countdownUp, 3, row);
            row++;

            controls.Controls.Add(new Label { Text = "Допуск, %", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 4, 0) }, 0, row);
            toleranceUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0.1m, Maximum = 20, Increment = 0.5m, DecimalPlaces = 1, Margin = new Padding(2) };
            controls.Controls.Add(toleranceUp, 1, row);
            controls.Controls.Add(new Label { Text = "Отдых, с", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(8, 6, 4, 0) }, 2, row);
            restDurUp = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0, Maximum = 60, Increment = 0.5m, DecimalPlaces = 1, Margin = new Padding(2) };
            controls.Controls.Add(restDurUp, 3, row);
            row++;

            FlowLayoutPanel checks = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
            practiceCheck = new CheckBox { Text = "Тренировочная попытка", AutoSize = true, Margin = new Padding(3, 3, 12, 3) };
            hintCheck = new CheckBox { Text = "Показывать цель", AutoSize = true, Checked = true, Margin = new Padding(3, 3, 12, 3) };
            valueCheck = new CheckBox { Text = "Показывать текущее значение", AutoSize = true, Checked = true, Margin = new Padding(3, 3, 12, 3) };
            checks.Controls.AddRange(new Control[] { practiceCheck, hintCheck, valueCheck });
            controls.Controls.Add(checks, 0, row);
            controls.SetColumnSpan(checks, 4);
            row++;

            FlowLayoutPanel btns = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
            Button startBtn = new Button { Text = "Начать", AutoSize = true, Margin = new Padding(2) };
            startBtn.Click += (s, e) => StartExercise();
            Button stopBtn = new Button { Text = "Стоп", AutoSize = true, Margin = new Padding(2) };
            stopBtn.Click += (s, e) => { ResetBeep(); sequenceActive = false; sequenceIndex = -1; exercise.Stop(); UpdateExerciseUi(); };
            cancelExerciseBtn = new Button { Text = "Отменить", AutoSize = true, Margin = new Padding(2) };
            cancelExerciseBtn.Click += (s, e) => { ResetBeep(); sequenceActive = false; sequenceIndex = -1; exercise.Cancel(); UpdateExerciseUi(); };
            Button repeatBtn = new Button { Text = "Повторить", AutoSize = true, Margin = new Padding(2) };
            repeatBtn.Click += (s, e) => { ResetBeep(); sequenceActive = false; exercise.Repeat(); UpdateExerciseUi(); };
            Button seqBtn = new Button { Text = "Последовательно", AutoSize = true, Margin = new Padding(2) };
            seqBtn.Click += (s, e) => StartSequence();
            btns.Controls.AddRange(new Control[] { startBtn, stopBtn, cancelExerciseBtn, repeatBtn, seqBtn });
            controls.Controls.Add(btns, 0, row);
            controls.SetColumnSpan(btns, 4);
            row++;

            exerciseInstructionLbl = new Label { Text = "", AutoSize = true, MaximumSize = new Size(700, 0), Dock = DockStyle.Fill, Margin = new Padding(2, 6, 2, 2) };
            controls.Controls.Add(exerciseInstructionLbl, 0, row);
            controls.SetColumnSpan(exerciseInstructionLbl, 4);
            layout.Controls.Add(controls, 0, 0);

            TableLayoutPanel right = new TableLayoutPanel();
            right.Dock = DockStyle.Fill;
            right.RowCount = 7;
            right.ColumnCount = 1;
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            exercisePromptLbl = new Label
            {
                Text = "ГОТОВ К УПРАЖНЕНИЮ",
                AutoSize = false,
                Dock = DockStyle.Fill,
                Height = 48,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 18f, FontStyle.Bold),
                BackColor = Color.FromArgb(245, 245, 245)
            };
            exerciseStateLbl = new Label { Text = "Состояние: не начато", AutoSize = false, Dock = DockStyle.Fill, Height = 24 };
            exerciseTargetLbl = new Label { Text = "Цель: —   Текущее: —", AutoSize = false, Dock = DockStyle.Fill, Height = 24 };
            exerciseSourceLbl = new Label { Text = "Повторение: —   Источник: —", AutoSize = false, Dock = DockStyle.Fill, Height = 24 };
            exerciseBar = new ProgressBar { Minimum = 0, Maximum = 100, Dock = DockStyle.Fill, Height = 22 };
            exerciseVisual = new Panel { Dock = DockStyle.Fill, Height = 34, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            exerciseVisual.Paint += (s, e) => PaintExerciseVisual(e.Graphics, exerciseVisual.ClientRectangle);
            EnableDoubleBuffer(exerciseVisual);
            resultsBox = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, MinimumSize = new Size(0, 90) };
            EnableDoubleBuffer(right);
            right.Controls.Add(exercisePromptLbl, 0, 0);
            right.Controls.Add(exerciseStateLbl, 0, 1);
            right.Controls.Add(exerciseTargetLbl, 0, 2);
            right.Controls.Add(exerciseSourceLbl, 0, 3);
            right.Controls.Add(exerciseBar, 0, 4);
            right.Controls.Add(exerciseVisual, 0, 5);
            right.Controls.Add(resultsBox, 0, 6);
            layout.Controls.Add(right, 1, 0);
            page.Controls.Add(layout);
            ApplyExerciseDefaults();
            return page;
        }

        NumericUpDown AddNumeric(TableLayoutPanel panel, string label, int columnOfLabel,
            decimal minimum, decimal maximum, decimal increment, ref int row)
        {
            panel.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 6, 4, 0) }, columnOfLabel, row);
            NumericUpDown numeric = new NumericUpDown { Dock = DockStyle.Fill, Minimum = minimum, Maximum = maximum,
                Increment = increment, DecimalPlaces = increment < 1 ? 1 : 0 };
            panel.Controls.Add(numeric, columnOfLabel + 1, row);
            row++;
            return numeric;
        }

        TabPage BuildHidTab()
        {
            TabPage page = new TabPage { Text = "Проверка Windows HID" };
            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 1;
            layout.RowCount = 6;
            layout.Padding = new Padding(12);
            hidStatusLbl = new Label { Text = "Опрос не запущен", AutoSize = false, Dock = DockStyle.Fill, Height = 24 };
            hidValueLbl = new Label { Text = "X (тормоз): —    Y (газ): —", AutoSize = false, Dock = DockStyle.Fill, Height = 28 };
            hidHostTimeLbl = new Label { Text = "Время хоста: —", AutoSize = false, Dock = DockStyle.Fill, Height = 24 };
            hidStartBtn = new Button { Text = "Начать опрос HID", Width = 170 };
            hidStartBtn.Click += (s, e) => StartHid(false);
            hidStopBtn = new Button { Text = "Остановить опрос", Width = 170 };
            hidStopBtn.Click += (s, e) => StopHid();
            Label note = new Label { Text = "Поле hid в DIAG — расчёт прошивки. Здесь читаются фактические оси Windows (winmm joyGetPosEx) с отдельными метками времени хоста. Физическую задержку усилия до HID без внешнего эталона не измеряем.",
                AutoSize = false, Dock = DockStyle.Fill, Height = 58 };
            layout.Controls.Add(hidStatusLbl, 0, 0);
            layout.Controls.Add(hidValueLbl, 0, 1);
            layout.Controls.Add(hidHostTimeLbl, 0, 2);
            FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, Height = 36 };
            buttons.Controls.AddRange(new Control[] { hidStartBtn, hidStopBtn });
            layout.Controls.Add(buttons, 0, 3);
            layout.Controls.Add(note, 0, 4);
            page.Controls.Add(layout);
            return page;
        }

        void ApplyExerciseDefaults()
        {
            if (exerciseCombo.SelectedIndex < 0) return;
            ExerciseDefinition definition = ExerciseDefinition.All()[exerciseCombo.SelectedIndex];
            durationUp.Value = (decimal)definition.DefaultDuration;
            targetUp.Value = (decimal)definition.DefaultTarget;
            repsUp.Value = definition.DefaultRepetitions;
            bool usesStartEnd = definition.UsesStartEnd || definition.Kind == ExerciseKind.SlowBrakeRelease;
            targetUp.Enabled = definition.UsesTarget && !usesStartEnd;
            durationUp.Enabled = !usesStartEnd;
            repsUp.Enabled = definition.UsesRepetitions;
            startPctUp.Value = (decimal)(definition.DefaultStartPercent > 0 ? definition.DefaultStartPercent : definition.DefaultTarget);
            endPctUp.Value = (decimal)definition.DefaultEndPercent;
            releaseDurUp.Value = (decimal)(definition.DefaultReleaseDuration > 0 ? definition.DefaultReleaseDuration : definition.DefaultDuration);
            holdDurUp.Value = (decimal)definition.DefaultHoldDuration;
            restDurUp.Value = (decimal)(definition.DefaultRestDuration > 0 ? definition.DefaultRestDuration : 1.0);

            startPctUp.Enabled = usesStartEnd;
            endPctUp.Enabled = definition.UsesStartEnd;
            releaseDurUp.Enabled = usesStartEnd;
            holdDurUp.Enabled = definition.UsesStartEnd;
            restDurUp.Enabled = true;
            if (definition.Kind == ExerciseKind.SlowBrakeRelease)
            {
                startPctUp.Value = (decimal)definition.DefaultTarget;
                endPctUp.Value = 0;
                releaseDurUp.Value = (decimal)definition.DefaultDuration;
                holdDurUp.Value = 0;
            }
            exerciseInstructionLbl.Text = definition.Instruction;
        }

        void StartExercise()
        {
            sequenceActive = false;
            sequenceIndex = -1;
            StartSelectedExercise();
        }

        void ConfigureExerciseFromUi(ExerciseDefinition definition)
        {
            if (definition.Kind == ExerciseKind.ReleaseWithHold || definition.Kind == ExerciseKind.SlowBrakeRelease)
            {
                double start = (double)startPctUp.Value;
                double end = definition.Kind == ExerciseKind.ReleaseWithHold ? (double)endPctUp.Value : 0;
                double release = (double)releaseDurUp.Value;
                double hold = definition.Kind == ExerciseKind.ReleaseWithHold ? (double)holdDurUp.Value : 0;
                double rest = (double)restDurUp.Value;
                exercise.ConfigureReleaseWithHold(definition.Kind, start, end, release, hold, rest,
                    (int)repsUp.Value, (double)countdownUp.Value, practiceCheck.Checked,
                    hintCheck.Checked, valueCheck.Checked);
            }
            else
            {
                exercise.Configure(definition.Kind, (double)durationUp.Value, (double)targetUp.Value,
                    (int)repsUp.Value, (double)countdownUp.Value, practiceCheck.Checked,
                    hintCheck.Checked, valueCheck.Checked);
            }
            exercise.TolerancePercent = (double)toleranceUp.Value;
        }

        void StartSelectedExercise()
        {
            if (exerciseCombo.SelectedIndex < 0) return;
            ExerciseDefinition definition = ExerciseDefinition.All()[exerciseCombo.SelectedIndex];
            ConfigureExerciseFromUi(definition);
            if (!sequenceActive) resultsBox.Items.Clear();
            ResetBeep();
            exercise.Start();
            Log("Упражнение: " + definition.Name + (sequenceActive ? " [последовательно]" : "") + " (безопасные условия!)");
            UpdateExerciseUi();
        }

        void StartSequence()
        {
            sequenceActive = true;
            sequenceIndex = 0;
            resultsBox.Items.Clear();
            RunSequenceIndex();
        }

        void RunSequenceIndex()
        {
            ExerciseDefinition[] all = ExerciseDefinition.All();
            if (sequenceIndex < 0 || sequenceIndex >= all.Length)
            {
                sequenceActive = false;
                sequenceIndex = -1;
                Log("Последовательность упражнений завершена");
                UpdateExerciseUi();
                return;
            }
            ExerciseDefinition def = all[sequenceIndex];
            exerciseCombo.SelectedIndex = sequenceIndex;
            ApplyExerciseDefaults();
            ConfigureExerciseFromUi(def);
            ResetBeep();
            exercise.Start();
            Log("Последовательность " + (sequenceIndex + 1) + "/" + all.Length + ": " + def.Name);
            UpdateExerciseUi();
        }

        void AdvanceSequence()
        {
            if (!sequenceActive) return;
            sequenceIndex++;
            RunSequenceIndex();
        }

        void PaintExerciseVisual(Graphics g, Rectangle r)
        {
            g.Clear(Color.White);
            int pad = 6;
            int y = r.Top + 8;
            int h = Math.Max(10, r.Height - 16);
            int x0 = r.Left + pad;
            int w = Math.Max(10, r.Width - pad * 2);
            using (Pen border = new Pen(Color.FromArgb(160, 160, 160)))
                g.DrawRectangle(border, x0, y, w, h);
            if (exercise.VisualHint && exercise.Phase != ExercisePhase.Idle)
            {
                double t = Math.Max(0, Math.Min(100, exercise.TargetPercent));
                int tx = x0 + (int)(t / 100.0 * w);
                using (Pen targetPen = new Pen(Color.FromArgb(200, 60, 60), 2))
                    g.DrawLine(targetPen, tx, y - 2, tx, y + h + 2);
                using (Font f = new Font(FontFamily.GenericSansSerif, 7f))
                using (Brush b = new SolidBrush(Color.FromArgb(160, 40, 40)))
                    g.DrawString("цель " + t.ToString("0.0", CultureInfo.InvariantCulture) + "%", f, b, Math.Min(r.Right - 70, tx + 3), y - 1);
            }
            double? actual = CurrentPercentForExercise();
            if (exercise.ShowCurrentValue && actual.HasValue)
            {
                double a = Math.Max(0, Math.Min(100, actual.Value));
                int ax = x0 + (int)(a / 100.0 * w);
                using (Pen curPen = new Pen(Color.FromArgb(30, 100, 180), 2))
                    g.DrawLine(curPen, ax, y - 2, ax, y + h + 2);
            }
        }

        void UpdateExerciseUi()
        {
            if (exerciseStateLbl == null) return;
            double? actual = CurrentPercentForExercise();
            string actualText = actual.HasValue
                ? actual.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                : "—";
            double targetValue = exercise.Phase == ExercisePhase.Prepare || exercise.Phase == ExercisePhase.Countdown
                ? (exercise.Kind == ExerciseKind.FastPressRelease ? 0 : exercise.PrepareTargetPercent())
                : exercise.TargetPercent;
            string targetText = targetValue.ToString("0.0", CultureInfo.InvariantCulture) + "%";
            int attemptDisplay = exercise.AttemptIndex;
            if (exercise.Phase == ExercisePhase.Finished && exercise.AttemptCount > 0)
                attemptDisplay = Math.Min(exercise.AttemptCount, Math.Max(1, attemptDisplay));
            string repText = exercise.AttemptCount > 0
                ? attemptDisplay + "/" + exercise.AttemptCount
                : "—";
            string phase;
            string prompt;
            Color promptBack = Color.FromArgb(245, 245, 245);
            Color promptFore = Color.Black;

            switch (exercise.Phase)
            {
                case ExercisePhase.Prepare:
                {
                    string pedalName = exerciseChannelCombo != null && exerciseChannelCombo.SelectedIndex == 1 ? "ГАЗ" : "ТОРМОЗ";
                    phase = "Подготовка: доведите до " + targetText + " и стабилизируйте";
                    prompt = "НАЖМИТЕ " + pedalName + " ДО " + targetText;
                    if (actual.HasValue && Math.Abs(actual.Value - targetValue) <= exercise.TolerancePercent)
                        prompt = "УДЕРЖИВАЙТЕ " + targetText + "  стабилизация...";
                    promptBack = Color.FromArgb(255, 236, 179);
                    break;
                }
                case ExercisePhase.Countdown:
                {
                    int sec = Math.Max(1, (int)Math.Ceiling(exercise.CountdownRemaining));
                    if (exercise.Kind == ExerciseKind.FastPressRelease)
                    {
                        phase = "Отсчёт: отпустите педаль полностью, осталось " + sec + " с";
                        prompt = "ОТПУСТИТЕ ПЕДАЛЬ ПОЛНОСТЬЮ  " + sec + " с";
                        promptBack = Color.FromArgb(255, 224, 178);
                    }
                    else
                    {
                        phase = "Отсчёт: удерживайте " + targetText + ", осталось " + sec + " с";
                        prompt = "УДЕРЖИВАЙТЕ " + targetText + "  " + sec + " с";
                        promptBack = Color.FromArgb(187, 222, 251);
                    }
                    break;
                }
                case ExercisePhase.Running:
                {
                    double rem = Math.Max(0, exercise.Remaining);
                    phase = "Повторение " + repText + "  осталось " + rem.ToString("0.0", CultureInfo.InvariantCulture) + " с";
                    prompt = GetExercisePrompt(rem);
                    if (prompt.StartsWith("ПЛАВНО НАЖИМАЙ")) promptBack = Color.FromArgb(200, 230, 201);
                    else if (prompt.StartsWith("ПЛАВНО ОТПУСКАЙ") || prompt.StartsWith("ОТПУСКАЙ")) promptBack = Color.FromArgb(255, 224, 178);
                    else if (prompt.StartsWith("УДЕРЖИВАЙТЕ")) promptBack = Color.FromArgb(187, 222, 251);
                    else promptBack = Color.FromArgb(225, 245, 254);
                    break;
                }
                case ExercisePhase.Rest:
                {
                    double restRem = Math.Max(0, exercise.RestRemaining);
                    phase = "Отдых перед следующей попыткой" + (restRem > 0 ? "  осталось " + restRem.ToString("0.0", CultureInfo.InvariantCulture) + " с" : "");
                    prompt = "ОТДЫХ";
                    promptBack = Color.FromArgb(255, 236, 179);
                    break;
                }
                case ExercisePhase.Finished:
                    phase = "Завершено";
                    prompt = "УПРАЖНЕНИЕ ЗАВЕРШЕНО";
                    promptBack = Color.FromArgb(200, 230, 201);
                    break;
                default:
                    phase = "Не начато";
                    prompt = "ГОТОВ К УПРАЖНЕНИЮ";
                    break;
            }

            // E13.3 (M-03): писать только при реальном изменении.
            SetTextIfChanged(exercisePromptLbl, prompt);
            SetColorIfChanged(exercisePromptLbl, promptBack, false);
            SetColorIfChanged(exercisePromptLbl, promptFore, true);
            SetTextIfChanged(exerciseStateLbl, "Состояние: " + phase);
            SetTextIfChanged(exerciseTargetLbl, "Цель: " + targetText + "   Текущее: " + actualText);
            SetTextIfChanged(exerciseSourceLbl, "Повторение: " + repText + "   Источник: " + (lastHid != null ? "Windows HID" : "расчётный hid"));
            int newBar = exercise.Phase == ExercisePhase.Running
                ? (int)Math.Max(0, Math.Min(100, 100 * exercise.Elapsed / Math.Max(0.5, exercise.Duration)))
                : 0;
            bool barChanged = newBar != lastExBar;
            if (barChanged)
            {
                exerciseBar.Value = newBar;
                lastExBar = newBar;
            }
            // E13.3 (rev.2): обновлять список только при фактическом изменении
            // результатов; без перерисовки на каждом тике; последняя попытка сверху.
            int resultsCount = exercise.Results.Count;
            string resultsSig = resultsCount.ToString(CultureInfo.InvariantCulture);
            if (resultsCount > 0)
            {
                ExerciseAttemptResult last = exercise.Results[resultsCount - 1];
                resultsSig += "|" + last.Index + "|" + last.Success + "|" +
                    last.MeanError.ToString("0.0", CultureInfo.InvariantCulture);
            }
            if (!string.Equals(resultsSig, lastResultsSig, StringComparison.Ordinal))
            {
                lastResultsSig = resultsSig;
                resultsBox.BeginUpdate();
                resultsBox.Items.Clear();
                for (int i = resultsCount - 1; i >= 0; i--)
                {
                    ExerciseAttemptResult result = exercise.Results[i];
                    resultsBox.Items.Add("Попытка " + result.Index + (result.Practice ? " (трен.)" : "") + ": " +
                        (result.Success ? "успешно" : "неудачно") +
                        " (погрешность " + result.MeanError.ToString("0.0", CultureInfo.InvariantCulture) + "%)");
                }
                resultsBox.EndUpdate();
            }
            bool actualHas = actual.HasValue;
            double actualVal = actual.HasValue ? actual.Value : 0;
            bool visualChanged = (int)exercise.Phase != lastExPhase || barChanged ||
                (Math.Abs(targetValue - lastExTarget) > 1e-9) ||
                (actualHas != lastExActualHas) || (actualHas && Math.Abs(actualVal - lastExActual) > 1e-9);
            if (visualChanged && exerciseVisual != null)
            {
                lastExPhase = (int)exercise.Phase;
                lastExTarget = targetValue;
                lastExActualHas = actualHas;
                lastExActual = actualVal;
                exerciseVisual.Invalidate();
            }
        }

        static void SetTextIfChanged(Control label, string value)
        {
            if (label == null) return;
            if (!string.Equals(label.Text, value, StringComparison.Ordinal)) label.Text = value;
        }

        static void SetColorIfChanged(Label label, Color value, bool foreground)
        {
            if (label == null) return;
            Color current = foreground ? label.ForeColor : label.BackColor;
            if (current.ToArgb() != value.ToArgb())
            {
                if (foreground) label.ForeColor = value;
                else label.BackColor = value;
            }
        }

        string GetExercisePrompt(double remainingSeconds)
        {
            double d = Math.Max(0.5, exercise.Duration);
            double elapsed = Math.Max(0, exercise.Elapsed);
            string rem = remainingSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " с";
            switch (exercise.Kind)
            {
                case ExerciseKind.SlowPressRelease:
                {
                    double half = d / 2.0;
                    if (elapsed <= half)
                        return "ПЛАВНО НАЖИМАЙ  " + Math.Max(0, half - elapsed).ToString("0.0", CultureInfo.InvariantCulture) + " с";
                    return "ПЛАВНО ОТПУСКАЙ  " + Math.Max(0, d - elapsed).ToString("0.0", CultureInfo.InvariantCulture) + " с";
                }
                case ExerciseKind.SlowBrakeRelease:
                    return "ПЛАВНО ОТПУСКАЙТЕ  " + rem;
                case ExerciseKind.ReleaseWithHold:
                {
                    double release = Math.Max(0.5, exercise.ReleaseDuration);
                    if (elapsed <= release)
                        return "ПЛАВНО ОТПУСКАЙТЕ  " + Math.Max(0, release - elapsed).ToString("0.0", CultureInfo.InvariantCulture) + " с";
                    double holdRem = Math.Max(0, exercise.HoldDuration - (elapsed - release));
                    return "УДЕРЖИВАЙТЕ " + exercise.EndPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%  " +
                        holdRem.ToString("0.0", CultureInfo.InvariantCulture) + " с";
                }
                case ExerciseKind.FastPressRelease:
                {
                    double cycle = Math.Max(0.2, d);
                    bool press = (elapsed % cycle) < cycle / 2.0;
                    double phaseRem = press ? (cycle / 2.0 - (elapsed % cycle)) : (cycle - (elapsed % cycle));
                    return (press ? "БЫСТРО НАЖМИ  " : "ОТПУСКАЙ  ") + Math.Max(0, phaseRem).ToString("0.0", CultureInfo.InvariantCulture) + " с";
                }
                case ExerciseKind.HoldPercent:
                case ExerciseKind.PartialThrottleHold:
                    return "УДЕРЖИВАЙТЕ " + exercise.TargetPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%  " + rem;
                case ExerciseKind.Idle:
                    return "НЕ НАЖИМАЙТЕ ПЕДАЛИ  " + rem;
                case ExerciseKind.Free:
                    return "СВОБОДНАЯ ЗАПИСЬ  " + rem;
                default:
                    return "ВЫПОЛНЯЙТЕ УПРАЖНЕНИЕ  " + rem;
            }
        }

        internal static double HidEstToPercent(int hid)
        {
            // E10: DIAG HID_EST is 16-bit 0..65535 per protocol.
            return Math.Max(0.0, Math.Min(100.0, hid * 100.0 / 65535.0));
        }

        internal static double WinHidToPercent(int value)
        {
            // Windows HID axes are 0..65535; exercises compare in percent 0..100.
            return Math.Max(0.0, Math.Min(100.0, value * 100.0 / 65535.0));
        }

        // E14.4 S5 (DIA-04): пригодное значение для упражнения/показа —
        // свежий HID (≤500 мс, источник работает, для Live подтверждён конфиг),
        // иначе свежий валидный DIAG выбранного канала. Playback не оценивается.
        bool TryGetFreshPercent(out double percent, out string sourceKind, out long hidTicks, out DiagFrame diagFrame)
        {
            percent = 0; sourceKind = null; hidTicks = 0; diagFrame = null;
            int index = exerciseChannelCombo == null ? 0 : exerciseChannelCombo.SelectedIndex;
            if (index < 0) index = 0;
            if (index > 1) index = 1;
            if (lastHid != null && activeHid != null && activeHid.IsRunning && CurrentSourceMode() != DataSourceMode.Playback)
            {
                DateTime nowUtc = DateTime.UtcNow;
                if (nowUtc - lastHid.HostUtc <= TimeSpan.FromMilliseconds(500) && lastHid.HostUtc <= nowUtc.AddSeconds(1))
                {
                    if (CurrentSourceMode() != DataSourceMode.Live || ConfigFromCurrentSession())
                    {
                        int hid16 = index == 0 ? lastHid.X : lastHid.Y;
                        percent = WinHidToPercent(hid16);
                        sourceKind = "HID";
                        hidTicks = lastHid.HostTicks;
                        return true;
                    }
                }
            }
            if (CurrentSourceMode() == DataSourceMode.Playback) return false;
            DiagFrame frame = LastFrame((PedalChannel)index);
            if (frame == null || !frame.IsSample || !frame.Valid) return false;
            if (!stats[index].HasFreshMeasurement(Stopwatch.GetTimestamp())) return false;
            percent = HidEstToPercent((int)frame.Hid);
            sourceKind = "DIAG";
            diagFrame = frame;
            return true;
        }

        double? CurrentPercentForExercise()
        {
            double percent; string kind; long hidTicks; DiagFrame frame;
            return TryGetFreshPercent(out percent, out kind, out hidTicks, out frame) ? (double?)percent : null;
        }

        // E14.4 S5: контекст попытки (источник+поколение+канал) и дедуп учтённого
        // отсчёта по существующим полям; смена контекста/источника или разрыв
        // >500 мс помечают попытку непригодной (DIA-04, уточнение владельца).
        int trackedExerciseAttempt = -1;
        string exerciseContextKey;
        string exerciseSourceKind;
        bool exerciseAttemptInvalid;
        bool hasCountedExerciseSample;
        long lastCountedHidTicks;
        uint lastCountedSeq;
        ulong lastCountedUnwrapped;
        long lastCountedHostTicks;

        string ExerciseContextKey()
        {
            int index = exerciseChannelCombo == null ? 0 : exerciseChannelCombo.SelectedIndex;
            DataSourceMode mode = CurrentSourceMode();
            int gen;
            if (mode == DataSourceMode.Synthetic) gen = SyntheticGenerationMarker;
            else if (mode == DataSourceMode.Live && session != null) gen = session.CurrentGeneration;
            else gen = -3;
            return mode + "|" + gen + "|" + index;
        }

        void InvalidateExerciseAttempt(string why)
        {
            if (exerciseAttemptInvalid) return;
            exerciseAttemptInvalid = true;
            exercise.MarkAttemptIncomplete();
            Log("Упражнение: " + why + " — попытка не оценена");
        }

        double? GetExerciseTickPercent()
        {
            if (exercise.Phase == ExercisePhase.Idle || exercise.Phase == ExercisePhase.Finished)
            {
                trackedExerciseAttempt = -1;
                exerciseContextKey = null;
                exerciseSourceKind = null;
                exerciseAttemptInvalid = false;
                hasCountedExerciseSample = false;
            }
            if (exercise.AttemptIndex != trackedExerciseAttempt)
            {
                trackedExerciseAttempt = exercise.AttemptIndex;
                exerciseContextKey = null;
                exerciseSourceKind = null;
                exerciseAttemptInvalid = false;
                hasCountedExerciseSample = false;
                lastCountedHostTicks = 0;
            }
            if (exercise.Phase != ExercisePhase.Running)
            {
                double pct0; string kind0; long ht0; DiagFrame f0;
                return TryGetFreshPercent(out pct0, out kind0, out ht0, out f0) ? (double?)pct0 : null;
            }
            string context = ExerciseContextKey();
            if (exerciseContextKey == null) exerciseContextKey = context;
            if (exerciseContextKey != context)
            {
                InvalidateExerciseAttempt("источник или поколение изменились во время попытки");
                return null;
            }
            if (exerciseAttemptInvalid) return null;
            long nowTicks = Stopwatch.GetTimestamp();
            if (hasCountedExerciseSample)
            {
                double gapMs = (nowTicks - lastCountedHostTicks) * 1000.0 / Stopwatch.Frequency;
                if (gapMs > 500)
                {
                    InvalidateExerciseAttempt("разрыв данных более 500 мс");
                    return null;
                }
            }
            double percent; string kind; long hidTicks; DiagFrame frame;
            if (!TryGetFreshPercent(out percent, out kind, out hidTicks, out frame)) return null;
            if (exerciseSourceKind == null) exerciseSourceKind = kind;
            else if (exerciseSourceKind != kind)
            {
                InvalidateExerciseAttempt("источник данных изменился во время попытки");
                return null;
            }
            if (kind == "HID")
            {
                if (hasCountedExerciseSample && hidTicks == lastCountedHidTicks) return null;
                lastCountedHidTicks = hidTicks;
            }
            else
            {
                if (hasCountedExerciseSample && frame.Seq == lastCountedSeq && frame.UnwrappedTimeMs == lastCountedUnwrapped) return null;
                lastCountedSeq = frame.Seq;
                lastCountedUnwrapped = frame.UnwrappedTimeMs;
            }
            hasCountedExerciseSample = true;
            lastCountedHostTicks = nowTicks;
            return percent;
        }

        DiagFrame LastFrame(PedalChannel channel)
        {
            DiagFrame[] statuses = series[ChannelUtil.Index(channel)].StatusSnapshot();
            SamplePoint[] points = series[ChannelUtil.Index(channel)].Snapshot();
            if (points.Length == 0) return null;
            SamplePoint last = points[points.Length - 1];
            DiagFrame frame = new DiagFrame();
            frame.Channel = channel;
            frame.Kind = FrameKind.Sample;
            frame.Seq = last.Seq;
            frame.TimestampMs = (uint)last.TimeMs;
            frame.UnwrappedTimeMs = last.TimeMs;
            frame.Raw = last.Raw;
            frame.Median = last.Median;
            frame.Filtered = last.Filtered;
            frame.Hid = last.Hid;
            frame.Valid = last.Valid;
            frame.Accepted = last.Accepted;
            frame.MedianUsed = last.MedianUsed;
            frame.FilteredUsed = last.FilteredUsed;
            frame.Drop = last.Drop;
            frame.HostUtc = last.HostUtc;
            if (statuses.Length > 0 && statuses[statuses.Length - 1].UnwrappedTimeMs > last.TimeMs)
            {
                frame.Valid = false;
                frame.Kind = FrameKind.ValidityLoss;
            }
            return frame;
        }

        void OnHidStatusChanged(string text)
        {
            Ui(() => hidStatusLbl.Text = text);
        }

        void StartHid(bool manual)
        {
            if (activeHid != null && activeHid.IsRunning) return;
            activeHid = manual ? (IHidSource)manualHid : winmmHid;
            // E14.4 S5 (DIA-08): симметричная подписка — повторный или неудачный
            // старт не накапливает обработчики на долгоживущем источнике.
            activeHid.SampleReceived -= OnHidSample;
            activeHid.StatusChanged -= OnHidStatusChanged;
            activeHid.SampleReceived += OnHidSample;
            activeHid.StatusChanged += OnHidStatusChanged;
            activeHid.Start();
        }

        void StopHid()
        {
            if (activeHid == null) return;
            activeHid.Stop();
            activeHid.SampleReceived -= OnHidSample;
            activeHid.StatusChanged -= OnHidStatusChanged;
            activeHid = null;
            lastHid = null; // остановленный HID не подавляет DIAG fallback (DIA-04)
        }

        void OnHidSample(HostHidSample sample)
        {
            lastHid = sample;
            CsvRecorder recHid = recorder;
            if (recHid != null) recHid.EnqueueHid(sample);
            Ui(() =>
            {
                hidValueLbl.Text = "X (тормоз): " + sample.X + "    Y (газ): " + sample.Y;
                hidHostTimeLbl.Text = "Время хоста: ticks=" + sample.HostTicks + ", UTC=" + FormatUtil.Utc(sample.HostUtc);
            });
        }

        // E14.4 S2: отбросить ещё не показанные кадры при смене источника —
        // запоздалые кадры старой сессии не должны попасть в новые графики.
        void DrainUiQueue()
        {
            DiagFrame dropped;
            while (uiQueue.TryDequeue(out dropped)) { }
        }

        void StopSynthetic()
        {
            if (syntheticReader != null) { syntheticReader.Stop(); syntheticReader = null; }
            if (syntheticTransport != null) { syntheticTransport.Close(); syntheticTransport = null; }
            syntheticMode = false;
        }

        void Ui(Action action)
        {
            if (IsDisposed) return;
            if (IsHandleCreated && InvokeRequired) BeginInvoke(action);
            else action();
        }

        static void EnableDoubleBuffer(Control control)
        {
            PropertyInfo prop = typeof(Control).GetProperty("DoubleBuffered",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (prop != null) prop.SetValue(control, true, null);
        }

        // E13.3: явный режим источника данных (M-04).
        DataSourceMode CurrentSourceMode()
        {
            if (syntheticMode && syntheticReader != null) return DataSourceMode.Synthetic;
            if (playbackData != null) return DataSourceMode.Playback;
            if (session != null && session.IsConnected) return DataSourceMode.Live;
            return DataSourceMode.None;
        }

        bool ConfigFromCurrentSession()
        {
            DeviceSession s = session;
            if (s == null || configSession != s) return false;
            return configEpoch == s.CurrentGeneration;
        }

        string ConfigRawLine()
        {
            return config != null ? config.RawLine : null;
        }

        // E14.4 S1: потокобезопасная часть сброса гейта (без касания контролов) —
        // вызывается в reader-потоке до постинга сообщения в форму, чтобы устаревший
        // снимок конфигурации перестал проходить гейт немедленно (DIA-01).
        void InvalidateGateCore()
        {
            configSession = null;
            configEpoch = -1;
            Interlocked.Increment(ref configRevision);
        }

        // E13.3 (Q5): сброс разрешения live-записи (конфигурация для отображения
        // сохраняется, но гейт перестаёт её принимать).
        void ResetRecordingGate()
        {
            InvalidateGateCore();
            SyncRecordingUi();
        }

        // E14.4 S2: гейт старта записи по последнему принятому измерению —
        // свежесть ≤500 мс, текущее поколение/источник, rev = подтверждённый конфиг.
        bool FreshSampleGate(out string reason)
        {
            reason = null;
            if (config == null) { reason = "нет подтверждённой конфигурации"; return false; }
            if (lastSampleHostTicks == 0) { reason = "нет измерений от источника"; return false; }
            double ageMs = (Stopwatch.GetTimestamp() - lastSampleHostTicks) * 1000.0 / Stopwatch.Frequency;
            if (ageMs < 0 || ageMs > 500) { reason = "последнее измерение источника устарело"; return false; }
            if (CurrentSourceMode() == DataSourceMode.Synthetic)
            {
                if (lastSampleGen != SyntheticGenerationMarker) { reason = "последнее измерение не от синтетического источника"; return false; }
            }
            else
            {
                DeviceSession s = session;
                if (s == null || lastSampleGen != s.CurrentGeneration) { reason = "последнее измерение не от текущего поколения"; return false; }
            }
            if (lastSampleRev != config.Rev) { reason = "ревизия последнего измерения не совпадает с конфигурацией"; return false; }
            return true;
        }

        // E13.3 (M-02): единый источник состояния кнопки/REC/таймера.
        void SyncRecordingUi()
        {
            if (recordToggleBtn == null) return;
            bool active = recorder != null && recorder.IsActive;
            bool finishing = recorder != null && recorder.IsFinishing;
            if (active)
            {
                SetTextIfChanged(recordToggleBtn, "Остановить запись");
                recordToggleBtn.Enabled = true;
            }
            else if (finishing)
            {
                SetTextIfChanged(recordToggleBtn, "Завершение…");
                recordToggleBtn.Enabled = false;
            }
            else
            {
                string reason;
                bool gate = RecordingGate.Evaluate(CurrentSourceMode(), session != null,
                    session != null && session.IsConnected, config, ConfigFromCurrentSession(),
                    ConfigRawLine(), out reason);
                SetTextIfChanged(recordToggleBtn, "Начать запись");
                recordToggleBtn.Enabled = gate;
                if (recorder == null)
                {
                    if (!gate)
                    {
                        lastBlockReason = reason;
                        SetTextIfChanged(recordStatusLbl, reason);
                    }
                    else if (!string.IsNullOrEmpty(lastBlockReason) &&
                        string.Equals(recordStatusLbl.Text, lastBlockReason, StringComparison.Ordinal))
                    {
                        lastBlockReason = null;
                        SetTextIfChanged(recordStatusLbl, "");
                    }
                }
            }
            if (recordTimerLbl != null)
                SetColorIfChanged(recordTimerLbl, active ? Color.Red : Color.Black, true);
            if (recIndicator != null) recIndicator.Invalidate();
        }

        void PaintRecIndicator(Graphics g)
        {
            if (!recVisible) return;
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(220, 30, 30)))
                g.FillEllipse(brush, 2, 5, 12, 12);
            using (Font font = new Font("Segoe UI", 8f, FontStyle.Bold))
            using (SolidBrush text = new SolidBrush(Color.FromArgb(220, 30, 30)))
                g.DrawString("REC", font, text, 16, 3);
        }

        // E13.3 (M-01): потокобезопасная очередь звука без накопления.
        void EnqueueBeep(BeepToken token)
        {
            lock (beepLock)
            {
                pendingBeep = token;
                pendingBeepValid = true;
                if (beepBusy == 0)
                {
                    beepBusy = 1;
                    ThreadPool.QueueUserWorkItem(_ => BeepWorker());
                }
            }
        }

        void BeepWorker()
        {
            while (true)
            {
                BeepToken token;
                lock (beepLock)
                {
                    if (!pendingBeepValid)
                    {
                        beepBusy = 0;   // освобождение строго под замком
                        return;
                    }
                    token = pendingBeep;
                    pendingBeepValid = false;
                }

                int epoch = Thread.VolatileRead(ref beepEpoch);
                ExercisePhase phase = (ExercisePhase)Thread.VolatileRead(ref currentBeepPhase);
                int attempt = Thread.VolatileRead(ref currentBeepAttempt);
                int second = Thread.VolatileRead(ref currentBeepSecond);

                if (CountdownSignal.IsCurrent(token, epoch, phase, attempt, second))
                {
                    IBeepPlayer player = beepPlayer;
                    if (player != null) { try { player.Play(token.Go ? 1200 : 800, 100); } catch { } }
                    if (token.Go)
                    {
                        Thread.Sleep(120);
                        // E13.3 (M-01): повторная проверка актуальности перед вторым Play.
                        epoch = Thread.VolatileRead(ref beepEpoch);
                        phase = (ExercisePhase)Thread.VolatileRead(ref currentBeepPhase);
                        attempt = Thread.VolatileRead(ref currentBeepAttempt);
                        second = Thread.VolatileRead(ref currentBeepSecond);
                        if (CountdownSignal.IsCurrent(token, epoch, phase, attempt, second))
                        {
                            IBeepPlayer again = beepPlayer;
                            if (again != null) { try { again.Play(1200, 100); } catch { } }
                        }
                    }
                }
            }
        }

        void ResetBeep()
        {
            Interlocked.Increment(ref beepEpoch);
            countdownSignal.Reset();
        }

        void Log(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text;
            Ui(() => { if (logBox != null && logBox.Items.Count < 2000) logBox.Items.Add(line); });
        }

        void RefreshPorts()
        {
            string selected = portCombo.SelectedItem as string;
            portCombo.Items.Clear();
            foreach (string name in SerialPort.GetPortNames()) portCombo.Items.Add(name);
            if (selected != null && portCombo.Items.Contains(selected)) portCombo.SelectedItem = selected;
            else if (portCombo.Items.Count > 0) portCombo.SelectedIndex = 0;
        }

        void ToggleConnection()
        {
            if (session != null)
            {
                // E14.4 S2: ручное отключение завершает активную запись до разрыва.
                if (recorder != null && (recorder.IsActive || recorder.IsFinishing))
                {
                    Log("Запись остановлена: отключение контроллера");
                    StopRecording();
                }
                session.Stop();
                session = null;
                ResetRecordingGate();
                statusLbl.Text = "Отключено";
                connectBtn.Text = "Подключить";
                Log("Отключено");
                SyncRecordingUi();
                return;
            }
            if (portCombo.SelectedItem == null)
            {
                Log("Выберите COM-порт");
                return;
            }
            if (syntheticMode)
            {
                Log("Синтетический режим: реальное подключение недоступно");
                return;
            }
            string port = portCombo.SelectedItem.ToString();
            session = new DeviceSession();
            WireSession(session);
            session.Connect(port);
            SetHidScale(65535, true);
            connectBtn.Text = "Отключить";
            statusLbl.Text = "Подключение: " + port;
            SyncRecordingUi();
        }

        void RequestConfig()
        {
            if (syntheticMode)
            {
                config = Program.SyntheticConfig();
                UpdateConfigLabels();
                Log("Конфигурация: синтетическая");
                return;
            }
            if (session == null) { Log("Нет подключения"); return; }
            // E14.4 S2 (DIA-02): GET во время записи не выполняется (иначе DIAG ON/
            // ревизия могут разорвать поток посреди файла); сначала Stop.
            if (recorder != null && recorder.IsActive)
            {
                Log("GET недоступен во время активной записи: остановите запись");
                return;
            }
            session.RequestConfig();
            Log("Запрошена конфигурация (GET)");
        }

        void SetHidScale(int hidMax, bool valid)
        {
            foreach (SignalPlot plot in plots)
            {
                plot.HidMax = hidMax;
                plot.HidScaleValid = valid;
            }
        }

        // Публичный путь (в т.ч. тесты HID-шкалы): устанавливает конфигурацию без
        // гейта. Внутренний путь WireSession применяет полную проверку эпохи.
        public void ApplyLiveConfig(DiagnosticsConfig c)
        {
            if (c == null) return;
            config = c;
            if (session != null)
            {
                configSession = session;
                configEpoch = session.CurrentGeneration;
                Interlocked.Increment(ref configRevision);
            }
            UpdateConfigLabels();
            SetHidScale(65535, true);
            Log("Конфигурация получена: " + c.FirmwareVersion + " / " + c.ProtocolVersion);
            SyncRecordingUi();
        }

        void ApplyLiveConfig(DiagnosticsConfig c, DeviceSession device, int gen)
        {
            if (c == null) return;
            if (device != session) return;              // запоздалое событие предыдущей сессии
            if (device == null || gen != device.CurrentGeneration) return; // предыдущее поколение
            if (!device.IsConnected) return;            // подключение уже завершено
            config = c;
            configSession = device;
            configEpoch = gen;
            Interlocked.Increment(ref configRevision);
            UpdateConfigLabels();
            SetHidScale(65535, true);
            Log("Конфигурация получена: " + c.FirmwareVersion + " / " + c.ProtocolVersion);
            SyncRecordingUi();
        }

        void WireSession(DeviceSession device)
        {
            device.FrameReceived += (gen, frame) => OnFrameReceived(gen, frame);
            device.MalformedLine += (gen, line) =>
            {
                if (gen != device.CurrentGeneration) return;
                Ui(() => Log("Повреждённая строка: " + line));
            };
            device.ConfigReceived += (gen, c) => { int g = gen; Ui(() => ApplyLiveConfig(c, device, g)); };
            device.CommandResult += (gen, text, ok) =>
            {
                if (gen != device.CurrentGeneration) return; // запоздалое событие старой эпохи
                if (!ok) InvalidateGateCore(); // ERR: снимок больше не подтверждён (DIA-01)
                Ui(() => { Log(text); if (!ok) SyncRecordingUi(); });
            };
            device.Failure += (gen, message) =>
            {
                if (gen != device.CurrentGeneration) return; // запоздалая ошибка старой эпохи
                InvalidateGateCore(); // до постинга в UI: гейт закрыт сразу (DIA-01)
                Ui(() => { statusLbl.Text = "Ошибка: " + message; Log(message); SyncRecordingUi(); });
            };
            device.Disconnected += (gen, reason) =>
            {
                if (gen != device.CurrentGeneration) return; // старая эпоха не трогает новую
                InvalidateGateCore();
                Ui(() =>
                {
                    ResetRecordingGate();
                    statusLbl.Text = "Связь потеряна: " + reason;
                    Log("Отключение контроллера: " + reason);
                    // E14.4 S2 (DIA-02): запись не переживает потерю источника.
                    if (recorder != null && (recorder.IsActive || recorder.IsFinishing))
                    {
                        Log("Запись остановлена: связь с контроллером потеряна");
                        StopRecordingWithReason("связь с контроллером потеряна");
                    }
                    SyncRecordingUi();
                });
            };
            device.Reconnecting += (gen, port) =>
            {
                if (gen != device.CurrentGeneration) return;
                InvalidateGateCore();
                Ui(() =>
                {
                    ResetRecordingGate();
                    statusLbl.Text = "Повторное подключение: " + port;
                    Log("Повторное подключение: " + port);
                });
            };
            device.Connected += (gen, port) => Ui(() =>
            {
                if (gen != device.CurrentGeneration) return;   // запоздалое Connected другого поколения
                if (configEpoch != gen)
                {
                    // E13.3 rev.3:Controller подключён — завершить воспроизведение и перейти в Live.
                    EnterLiveMode();
                    ResetRecordingGate();
                }
                statusLbl.Text = "Подключено: " + port + " (GET)";
                Log("Подключено: " + port);
            });
            device.Incompatible += (gen) =>
            {
                if (gen != device.CurrentGeneration) return; // запоздалое событие старой эпохи
                InvalidateGateCore();
                Ui(() =>
                {
                    ResetRecordingGate();
                    statusLbl.Text = "Несовместимый протокол (требуется 2.0.0)";
                    Log("Несовместимый протокол");
                });
            };
        }

        void OnFrameReceived(int gen, DiagFrame frame)
        {
            // E14.4 S2: запоздалый кадр предыдущей эпохи не попадает в запись,
            // графики и упражнения (DIA-02); Synthetic идёт отдельным путём ниже.
            DeviceSession s = session;
            if (s == null || gen != s.CurrentGeneration) return;
            OnFrameAccepted(frame, gen);
        }

        void OnFrameReceived(DiagFrame frame)
        {
            // Синтетический источник (demo/тесты): собственный маркер поколения.
            OnFrameAccepted(frame, SyntheticGenerationMarker);
        }

        void OnFrameAccepted(DiagFrame frame, int gen)
        {
            // Вызывается в потоке CDC: запись идёт сразу, интерфейс обновляется
            // только очередью, поэтому отрисовка не теряет измерения.
            lastAnyFrameHostTicks = Stopwatch.GetTimestamp();
            if (frame.IsSample)
            {
                lastSampleHostTicks = lastAnyFrameHostTicks;
                lastSampleRev = frame.Rev;
                lastSampleGen = gen;
            }
            CsvRecorder recFrame = recorder;
            if (recFrame != null && recFrame.IsActive)
            {
                if (recFrame.Generation == int.MinValue) recFrame.Generation = gen;
                if (gen == recFrame.Generation)
                {
                    if (frame.Rev == recFrame.ConfigRev) recFrame.EnqueueFrame(frame);
                    else if (Interlocked.Read(ref pendingRevStopRev) < 0)
                        Interlocked.CompareExchange(ref pendingRevStopRev, frame.Rev, -1); // остановка — в UI-потоке
                }
            }
            uiQueue.Enqueue(frame);
        }

        void StartSyntheticStream()
        {
            syntheticTransport = new MemoryTransport("SYNTHETIC");
            syntheticReader = new TelemetryReader(syntheticTransport, stats);
            syntheticReader.AutoDiag = false;
            syntheticReader.FrameReceived += OnFrameReceived;
            syntheticReader.ConfigReceived += c => Ui(() => { config = c; UpdateConfigLabels(); });
            syntheticReader.MalformedLine += line => Ui(() => Log("Повреждённая строка: " + line));
            syntheticReader.Start();
            SetHidScale(65535, true);
            ThreadPool.QueueUserWorkItem(_ => SyntheticFeed.Run(syntheticTransport, 160, 300, 12345));
        }

        public void LoadSyntheticSnapshot(int framesPerChannel)
        {
            SetHidScale(65535, true);
            List<string> lines = SyntheticFeed.Generate(framesPerChannel, 1, 1000, 6.25, 7, true);
            foreach (string line in lines)
            {
                DiagFrame frame;
                string error;
                if (!DiagParser.TryParse(line, out frame, out error)) continue;
                stats[ChannelUtil.Index(frame.Channel)].Process(frame, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                series[ChannelUtil.Index(frame.Channel)].Add(frame);
            }
            plots[0].Fit();
            plots[1].Fit();
            UpdateChannelLabels();
        }

        void UpdateConfigLabels()
        {
            if (config == null) return;
            versionLbl.Text = "Прошивка: " + config.FirmwareVersion + "   Протокол: " + config.ProtocolVersion;
            configLbl.Text = "Конфигурация: zB=" + config.ZeroB + " sB=" + config.SpanB +
                " dB=" + config.DeadzoneB + " cB=" + config.CurveB +
                " | zT=" + config.ZeroT + " sT=" + config.SpanT +
                " dT=" + config.DeadzoneT + " cT=" + config.CurveT +
                " | valid B/T=" + (config.ValidB ? "1" : "0") + "/" + (config.ValidT ? "1" : "0");
            ApplyDisplayMode();
        }

        void ApplyDisplayMode()
        {
            bool percent = displayModeCombo == null || displayModeCombo.SelectedIndex == 0;
            bool fixedScale = scaleModeCombo != null && scaleModeCombo.SelectedIndex == 1;
            if (scaleModeCombo != null) scaleModeCombo.Enabled = percent;
            if (!percent) fixedScale = false;
            for (int i = 0; i < 2; i++)
            {
                if (plots[i] == null) continue;
                plots[i].PercentMode = percent;
                plots[i].FixedPercentScale = fixedScale;
                plots[i].Config = config;
                plots[i].Invalidate();
            }
        }

        void ClearCharts()
        {
            series[0].Clear();
            series[1].Clear();
            plots[0].Fit();
            plots[1].Fit();
            Log("Графики очищены");
        }

        void StartRecording()
        {
            if (recorder != null && recorder.IsActive)
            {
                Log("Запись уже ведётся");
                return;
            }
            if (recorder != null && recorder.IsFinishing)
            {
                // E13.3 (M-02): повторный запуск во время завершения исключён.
                Log("Предыдущая запись ещё завершается, ожидаем...");
                recorder.WaitForFinish(3000);
                if (recorder.IsFinishing)
                {
                    MessageBox.Show(this,
                        "Предыдущая запись ещё не завершена. Дождитесь окончания сохранения или проверьте диск.",
                        "Запись CSV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                recorder = null;
            }

            // E13.3 (Q5): быстрая проверка гейта до диалога.
            string reason;
            if (!RecordingGate.Evaluate(CurrentSourceMode(), session != null,
                session != null && session.IsConnected, config, ConfigFromCurrentSession(),
                ConfigRawLine(), out reason))
            {
                Log("Запись недоступна: " + reason);
                SyncRecordingUi();
                return;
            }
            // E14.4 S2: свежее измерение текущего поколения/rev (без fresh GET).
            if (!FreshSampleGate(out reason))
            {
                Log("Запись недоступна: " + reason);
                SyncRecordingUi();
                return;
            }

            // E13.3 (H-02): снимок идентичности подключения/эпохи/ревизии/конфигурации.
            DeviceSession snapSession = session;
            int snapEpoch = snapSession != null ? snapSession.CurrentGeneration : -1;
            int snapRev = Thread.VolatileRead(ref configRevision);
            DiagnosticsConfig snapConfig = config;

            ISaveFileDialog dialog = saveFileDialogFactory();
            dialog.FileName = "diag-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".csv";
            DialogResult dialogResult = dialog.ShowDialog(this);
            string dialogPath = dialogResult == DialogResult.OK ? dialog.FileName : null;
            IDisposable disposableDialog = dialog as IDisposable;
            if (disposableDialog != null) disposableDialog.Dispose();
            if (dialogResult != DialogResult.OK) return;
            string path = dialogPath;

            // E13.3 (H-02, requirement 3): финальная проверка и запуск CsvRecorder
            // атомарны относительно изменения состояния DeviceSession (общий замок).
            DeviceSession s = snapSession;
            object gateLock = s != null ? s.GateSync : new object();
            lock (gateLock)
            {
                if (!RecordingGate.Evaluate(CurrentSourceMode(), s != null,
                    s != null && s.IsConnected, config, ConfigFromCurrentSession(),
                    ConfigRawLine(), out reason))
                {
                    Log("Запись отменена: " + reason);
                    SyncRecordingUi();
                    return;
                }
                if ((s != null && s.CurrentGeneration != snapEpoch) ||
                    Thread.VolatileRead(ref configRevision) != snapRev || !ReferenceEquals(config, snapConfig))
                {
                    // E13.3 (H-02): переподключение/изменение конфигурации во время диалога —
                    // отмена даже при наличии новой валидной конфигурации.
                    Log("Запись отменена: подключение или конфигурация изменились во время выбора файла");
                    SyncRecordingUi();
                    return;
                }
                if (!FreshSampleGate(out reason))
                {
                    Log("Запись отменена: " + reason);
                    SyncRecordingUi();
                    return;
                }
                int recorderGeneration = syntheticMode ? SyntheticGenerationMarker : (s != null ? s.CurrentGeneration : -1);
                sessionInfo = SessionInfo.Create(syntheticMode ? "SYNTHETIC" : (s == null ? "" : s.PortName), syntheticMode, recorderGeneration);
                try
                {
                    CsvRecorder next = new CsvRecorder(path, sessionInfo, config);
                    next.Generation = recorderGeneration;
                    next.Start();
                    recorder = next;
                }
                catch (Exception ex)
                {
                    recorder = null;
                    Log("Ошибка начала записи: " + ex.Message);
                    statusLbl.Text = "Ошибка записи: " + ex.Message;
                    MessageBox.Show(this, ex.Message, "Ошибка записи CSV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            recordWatch.Restart();
            recordStatusLbl.Text = "запись: " + Path.GetFileName(path);
            Log("Запись начата: " + path);
            SyncRecordingUi();
        }

        void StopRecording()
        {
            StopRecordingInternal(null, true);
        }

        // E14.4 S3: инициирует остановку без длительной блокировки UI;
        // автоматические причины (rev/disconnect/тишина) не показывают модальный диалог.
        void StopRecordingWithReason(string reason)
        {
            StopRecordingInternal(reason, false);
        }

        void StopRecordingInternal(string reason, bool showDialogOnError)
        {
            if (recorder == null) return;
            CsvRecorder local = recorder;
            if (reason != null) Log("Останов записи: " + reason);
            if (local.IsFinishing) { SyncRecordingUi(); return; }
            bool ok = local.Finish(250); // короткий grace для быстрого диска; UI не ждёт полный flush
            recordWatch.Stop();
            if (ok || local.IsWriterDone) FinalizeRecordingUi(local, showDialogOnError);
            else
            {
                recordStatusLbl.Text = "Завершение записи…";
                Log("Запись завершается…");
                SyncRecordingUi();
            }
        }

        void FinalizeRecordingUi(CsvRecorder local, bool showDialogOnError)
        {
            if (local == null) return;
            string status = "кадров: " + local.WrittenFrames + ", валидных SAMPLE: " + local.WrittenValidSamples + ", HID: " + local.WrittenHidSamples;
            if (local.DroppedItems > 0) status += ", потеряно в очереди записи: " + local.DroppedItems;
            if (!string.IsNullOrEmpty(local.LastError)) status += ", ошибка: " + local.LastError;
            else if (!local.IsPublished) status += ", ошибка: запись не опубликована (нет валидных измерений)";
            bool ok = local.IsCompleted && local.IsPublished;
            if (ok)
            {
                recordStatusLbl.Text = status;
                Log("Запись завершена: " + status);
            }
            else
            {
                recordStatusLbl.Text = "ЗАВЕРШЕНА С ОШИБКАМИ: " + status;
                Log("Запись завершена с ошибками/потерями: " + status);
                if (showDialogOnError)
                    MessageBox.Show(this,
                        "Запись завершена, но есть ошибки или потери.\n" + status + "\n\nНеопубликованная запись сохранена как " + Path.GetFileName(local.Path) + ".partial",
                        "Запись CSV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            if (ReferenceEquals(recorder, local)) recorder = null;
            SyncRecordingUi();
        }

        public static DiagnosticsConfig LoadConfigFromSessionData(SessionData data)
        {
            if (data == null) return null;
            DiagnosticsConfig cfg;
            string error;
            if (!string.IsNullOrEmpty(data.ConfigRaw) &&
                DiagnosticsConfig.TryParse(data.ConfigRaw, out cfg, out error))
            {
                return cfg;
            }

            // Fallback: reconstruct from individual metadata keys written by CsvRecorder.
            string ver = data.Get("firmware_version");
            string proto = data.Get("protocol_version");
            string zB = data.Get("config_zB"); string sB = data.Get("config_sB");
            string dB = data.Get("config_dB"); string cB = data.Get("config_cB");
            string zT = data.Get("config_zT"); string sT = data.Get("config_sT");
            string dT = data.Get("config_dT"); string cT = data.Get("config_cT");
            string pointsB = data.Get("config_pointsB"); string pointsT = data.Get("config_pointsT");
            string validB = data.Get("config_validB"); string validT = data.Get("config_validT");
            if (string.IsNullOrEmpty(ver) || string.IsNullOrEmpty(proto) ||
                string.IsNullOrEmpty(zB) || string.IsNullOrEmpty(sB) ||
                string.IsNullOrEmpty(dB) || string.IsNullOrEmpty(cB) ||
                string.IsNullOrEmpty(zT) || string.IsNullOrEmpty(sT) ||
                string.IsNullOrEmpty(dT) || string.IsNullOrEmpty(cT) ||
                string.IsNullOrEmpty(pointsB) || string.IsNullOrEmpty(pointsT))
            {
                DiagnosticsConfig partial = new DiagnosticsConfig();
                partial.FirmwareVersion = ver;
                partial.ProtocolVersion = proto;
                partial.RawLine = data.ConfigRaw ?? "";
                return partial;
            }
            if (string.IsNullOrEmpty(validB)) validB = "0";
            if (string.IsNullOrEmpty(validT)) validT = "0";
            string raw = "DATA ver=" + ver + " proto=" + proto +
                " zB=" + zB + " sB=" + sB + " dB=" + dB + " cB=" + cB +
                " rawB=0 axB=0 rejB=0" +
                " zT=" + zT + " sT=" + sT + " dT=" + dT + " cT=" + cT +
                " rawT=0 axT=0 rejT=0" +
                " validB=" + validB + " validT=" + validT +
                " customB=" + pointsB + " customT=" + pointsT;
            if (DiagnosticsConfig.TryParse(raw, out cfg, out error)) return cfg;
            DiagnosticsConfig fallback = new DiagnosticsConfig();
            fallback.FirmwareVersion = ver;
            fallback.ProtocolVersion = proto;
            fallback.RawLine = data.ConfigRaw ?? "";
            return fallback;
        }

        void OpenCsv()
        {
            string path;
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Filter = "CSV (*.csv)|*.csv";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                path = dialog.FileName;
            }
            // E14.4 S2: сначала загрузка и проверка файла; прежний режим
            // при ошибке не изменяется (DIA-02/DIA-05).
            SessionData data;
            try { data = CsvPlayback.Load(path); }
            catch (Exception ex)
            {
                Log("Не удалось открыть CSV: " + ex.Message);
                statusLbl.Text = "Ошибка открытия CSV";
                return;
            }
            if (data.Frames.Count == 0)
            {
                Log("В файле нет диагностических кадров");
                return;
            }
            TransitionToPlayback(data, path);
        }

        // Явный переход в Playback: остановить запись, Live и Synthetic, дренировать
        // UI-очередь прежнего источника, затем применить загруженные данные.
        void TransitionToPlayback(SessionData data, string path)
        {
            if (recorder != null && (recorder.IsActive || recorder.IsFinishing)) StopRecording();
            StopSynthetic();
            StopHid();
            if (session != null) { session.Stop(); session = null; connectBtn.Text = "Подключить"; }
            DrainUiQueue();
            ApplyPlaybackConfig(data, path);
            if (data.BadRows > 0 || data.Incomplete)
                Log("CSV загружен частично: кадров=" + data.Frames.Count + ", отброшено строк=" + data.BadRows + ", запись неполная");
        }

        // E10: реальный путь применения загруженного CSV (вызывается из OpenCsv).
        public void ApplyPlaybackConfig(SessionData data, string path)
        {
            playbackData = data;
            // E10: шкала HID соответствует текущему источнику, без наследования HidMax.
            if (data.HidRangeUnknown)
            {
                SetHidScale(65535, false);
                Log("CSV: разрядность HID не определена (нет/повреждены метаданные axmax); шкала HID не применяется. Миграция не выполняется.");
            }
            else if (data.Legacy10Bit)
            {
                SetHidScale(1023, true);
                Log("CSV: старый 10-битный формат (axmax!=65535); HID_EST интерпретируется как 0..1023. Миграция не выполняется.");
            }
            else
            {
                SetHidScale(65535, true);
            }
            playbackIndex = data.Frames.Count;
            playbackActive = false;
            playbackTimer.Stop();
            playBtn.Text = "Воспроизвести";
            recordWatch.Reset();
            SetTextIfChanged(recordTimerLbl, "00:00.0");
            SetColorIfChanged(recordTimerLbl, Color.Black, true);
            series[0].Clear();
            series[1].Clear();
            series[0].AddLoaded(data.Frames);
            series[1].AddLoaded(data.Frames);
            plots[0].Fit();
            plots[1].Fit();
            DiagnosticsConfig loaded = LoadConfigFromSessionData(data);
            bool hasCal = loaded != null && (loaded.SpanB > 0 || loaded.SpanT > 0);
            config = loaded;
            if (!hasCal)
            {
                if (displayModeCombo != null) displayModeCombo.SelectedIndex = 1; // Исходные значения
                Log("CSV: метаданные калибровки отсутствуют или неполны — включён режим исходных значений");
            }
            UpdateConfigLabels();
            statusLbl.Text = "Файл: " + Path.GetFileName(path) + " (" + data.Frames.Count + " кадров)" +
                (hasCal ? "" : " [калибровка недоступна, режим ADC/HID]");
            Log("Открыта запись: " + path + ", кадров " + data.Frames.Count);
        }

        void TogglePlayback()
        {
            if (playbackData == null)
            {
                Log("Сначала откройте CSV");
                return;
            }
            if (playbackActive)
            {
                playbackActive = false;
                playbackTimer.Stop();
                playBtn.Text = "Продолжить";
                return;
            }
            if (playbackIndex >= playbackData.Frames.Count)
            {
                playbackIndex = 0;
                series[0].Clear();
                series[1].Clear();
                recordWatch.Reset();
                SetTextIfChanged(recordTimerLbl, "00:00.0");
            }
            // E14.4 S4: опора Stopwatch по уже показанной позиции записанной шкалы —
            // resume после паузы не меняет позицию и не даёт catch-up всплеска.
            long firstMs = (long)playbackData.Frames[0].UnwrappedTimeMs;
            long currentMs = playbackIndex > 0 ? (long)playbackData.Frames[playbackIndex - 1].UnwrappedTimeMs : firstMs;
            if (currentMs < firstMs) currentMs = firstMs;
            playbackBaseTicks = Stopwatch.GetTimestamp() - MsToTicks(currentMs - firstMs);
            playbackActive = true;
            playbackTimer.Start();
            playBtn.Text = "Пауза";
        }

        static long MsToTicks(long ms)
        {
            return (long)(ms * (double)Stopwatch.Frequency / 1000.0);
        }

        // E13.3 rev.3: текущая позиция воспроизведения по фактическим данным CSV.
        long PlaybackPositionMs()
        {
            if (playbackData == null || playbackData.Frames.Count == 0) return 0;
            int idx = Math.Min(playbackIndex, playbackData.Frames.Count);
            if (idx <= 0) return 0;
            ulong start = playbackData.Frames[0].UnwrappedTimeMs;
            ulong current = playbackData.Frames[idx - 1].UnwrappedTimeMs;
            return current >= start ? (long)(current - start) : 0;
        }

        static string FormatClock(long ms)
        {
            if (ms < 0) ms = 0;
            long totalTenths = ms / 100;
            long minutes = totalTenths / 600;
            long seconds = (totalTenths / 10) % 60;
            long tenths = totalTenths % 10;
            return minutes.ToString("00", CultureInfo.InvariantCulture) + ":" +
                seconds.ToString("00", CultureInfo.InvariantCulture) + "." +
                tenths.ToString(CultureInfo.InvariantCulture);
        }

        // E13.3 rev.3: завершить воспроизведение и перейти в Live (без смешивания CSV и live).
        void EnterLiveMode()
        {
            playbackActive = false;
            playbackTimer.Stop();
            playbackData = null;
            playbackIndex = 0;
            DrainUiQueue(); // кадры прежнего источника не попадают в live-графики
            if (playBtn != null) playBtn.Text = "Воспроизвести";
            series[0].Clear();
            series[1].Clear();
            plots[0].Fit();
            plots[1].Fit();
            recordWatch.Reset();
            SetTextIfChanged(recordTimerLbl, "00:00.0");
            SyncRecordingUi();
        }

        void PlaybackTimerTick(object sender, EventArgs e)
        {
            if (!playbackActive || playbackData == null) return;
            // E13.3 rev.3: запоздалые тики воспроизведения после перехода в Live игнорируются.
            if (session != null && session.IsConnected) { EnterLiveMode(); return; }
            // E14.4 S4: показ по записанному UnwrappedTimeMs от Stopwatch —
            // равные метки в порядке файла, длинные провалы сохраняются.
            long elapsedMs = (long)((Stopwatch.GetTimestamp() - playbackBaseTicks) * 1000.0 / Stopwatch.Frequency);
            ulong first = playbackData.Frames[0].UnwrappedTimeMs;
            while (playbackIndex < playbackData.Frames.Count)
            {
                DiagFrame frame = playbackData.Frames[playbackIndex];
                ulong rel = frame.UnwrappedTimeMs >= first ? frame.UnwrappedTimeMs - first : 0;
                if ((long)rel > elapsedMs) break;
                playbackIndex++;
                DiagFrame copy = frame.Copy();
                int index = ChannelUtil.Index(copy.Channel);
                stats[index].Process(copy, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                copy.UnwrappedTimeMs = frame.UnwrappedTimeMs; // время кадра не пересчитывается
                series[index].Add(copy);
                plots[index].Invalidate();
            }
            UpdateChannelLabels();
            SetColorIfChanged(recordTimerLbl, Color.Black, true);
            SetTextIfChanged(recordTimerLbl, FormatClock(PlaybackPositionMs()));
            if (playbackIndex >= playbackData.Frames.Count)
            {
                playbackActive = false;
                playbackTimer.Stop();
                playBtn.Text = "Воспроизвести";
                // конечная позиция остаётся на таймере
            }
        }

        void UiTimerTick(object sender, EventArgs e)
        {
            // E14.4 S2: смена rev во время записи — остановка в UI-потоке, затем GET.
            long newRev = Interlocked.Exchange(ref pendingRevStopRev, -1);
            if (newRev >= 0 && recorder != null && recorder.IsActive)
            {
                Log("Запись остановлена: изменилась ревизия конфигурации (rev=" + newRev + ")");
                StopRecordingWithReason("изменилась ревизия конфигурации");
                if (session != null && session.IsConnected) RequestConfig();
            }
            // E14.4 S3: завершение записи в фоне — опрос существующим UI-таймером.
            if (recorder != null && recorder.IsWriterDone) FinalizeRecordingUi(recorder, false);
            // E14.4 S3: полное молчание источника >500 мс останавливает запись;
            // кадры любого вида (включая DIAGSTAT) молчанием не считаются.
            if (recorder != null && recorder.IsActive && lastAnyFrameHostTicks != 0)
            {
                DataSourceMode modeNow = CurrentSourceMode();
                if (modeNow == DataSourceMode.Live || modeNow == DataSourceMode.Synthetic)
                {
                    double silentMs = (Stopwatch.GetTimestamp() - lastAnyFrameHostTicks) * 1000.0 / Stopwatch.Frequency;
                    if (silentMs > 500)
                    {
                        Log("Запись остановлена: нет данных от источника (более 500 мс)");
                        StopRecordingWithReason("нет данных от источника");
                    }
                }
            }
            DiagFrame frame;
            int processed = 0;
            while (processed < 4000 && uiQueue.TryDequeue(out frame))
            {
                int index = ChannelUtil.Index(frame.Channel);
                stats[index].Process(frame, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                series[index].Add(frame);
                processed++;
            }
            if (processed > 0)
            {
                plots[0].Invalidate();
                plots[1].Invalidate();
            }
            UpdateChannelLabels();
            ExercisePhase phaseBefore = exercise.Phase;
            exercise.Tick(GetExerciseTickPercent());

            // E13.3 (M-01): актуальный контекст звука (потокобезопасный снимок).
            int curSecond = exercise.Phase == ExercisePhase.Countdown
                ? Math.Max(1, (int)Math.Ceiling(exercise.CountdownRemaining))
                : 0;
            Thread.VolatileWrite(ref currentBeepPhase, (int)exercise.Phase);
            Thread.VolatileWrite(ref currentBeepAttempt, exercise.AttemptIndex);
            Thread.VolatileWrite(ref currentBeepSecond, curSecond);

            int beepSecond;
            BeepKind beepKind = countdownSignal.Update(exercise.Phase, exercise.AttemptIndex,
                exercise.CountdownRemaining, out beepSecond);
            if (beepKind != BeepKind.None)
            {
                BeepToken token = new BeepToken();
                token.Epoch = Thread.VolatileRead(ref beepEpoch);
                token.Attempt = exercise.AttemptIndex;
                token.Second = beepSecond;
                token.Go = beepKind == BeepKind.Go;
                EnqueueBeep(token);
            }

            if (sequenceActive && phaseBefore != ExercisePhase.Finished && exercise.Phase == ExercisePhase.Finished)
                AdvanceSequence();
            UpdateExerciseUi();

            // E13.3 (M-02): мигание REC и красный таймер только при активной записи.
            bool active = recorder != null && recorder.IsActive;
            if (active)
            {
                bool on = (recordWatch.Elapsed.TotalMilliseconds % 1000) < 500;
                if (on != recVisible)
                {
                    recVisible = on;
                    if (recIndicator != null) recIndicator.Invalidate();
                }
                recordTimerLbl.Text = recordWatch.Elapsed.ToString(@"mm\:ss\.f", CultureInfo.InvariantCulture);
            }
            else if (recVisible)
            {
                recVisible = false;
                if (recIndicator != null) recIndicator.Invalidate();
            }
        }

        void UpdateChannelLabels()
        {
            long now = Stopwatch.GetTimestamp();
            long minTicks = Stopwatch.Frequency / 10; // max 10 Hz text refresh
            bool allowUpdate = (now - lastStatsUpdateTicks) >= minTicks;
            for (int i = 0; i < 2; i++)
            {
                ChannelStats s = stats[i];
                SamplePoint[] points = series[i].Snapshot();
                string values = "нет измерений";
                if (points.Length > 0)
                {
                    SamplePoint p = points[points.Length - 1];
                    values = "RAW " + FormatUtil.Int(p.Raw) + "   MED " + FormatUtil.Int(p.Median) +
                        "   FIL " + FormatUtil.Int(p.Filtered) + "   HID " + FormatUtil.UInt(p.Hid);
                }
                DiagFrame[] statuses = series[i].StatusSnapshot();
                if (statuses.Length > 0 && (points.Length == 0 ||
                    statuses[statuses.Length - 1].UnwrappedTimeMs > points[points.Length - 1].TimeMs))
                    values += "   [DIAGSTAT: RAW не подставляется]";
                string fresh = s.HasFreshMeasurement(now) ? "есть свежие измерения" : "НЕТ СВЕЖИХ ИЗМЕРЕНИЙ";
                string statText =
                    "seq=" + (s.HasSequence ? FormatUtil.UInt(s.LastSeq) : "—") +
                    "   t=" + (s.HasTime ? FormatUtil.UInt(s.LastDeviceTimeMs) + " мс" : "—") +
                    "   скорость=" + s.RateHz + " Гц   валидность=" + (s.Valid ? "да" : "нет") + "\n" +
                    "drop=" + FormatUtil.Int(s.ReportedDropTotal) + "   пропуски seq=" + FormatUtil.Int(s.MissingMeasurements) +
                    "   кадры=" + s.Frames + " (измерения " + s.MeasurementFrames + ", статусы " + s.StatusFrames + ")\n" +
                    "DIAGSTAT=" + s.ValidityLossEvents + "   повторы seq=" + s.SequenceResets +
                    "   дубликаты=" + s.DuplicateFrames + "   сбросы drop=" + s.DropResets + "\n" +
                    fresh + "   диапазон: " + plots[i].RangeText();
                if (allowUpdate && !string.Equals(values, lastValueText[i], StringComparison.Ordinal))
                {
                    valueLabels[i].Text = values;
                    lastValueText[i] = values;
                }
                if (allowUpdate && !string.Equals(statText, lastStatText[i], StringComparison.Ordinal))
                {
                    statLabels[i].Text = statText;
                    lastStatText[i] = statText;
                }
            }
            if (allowUpdate) lastStatsUpdateTicks = now;
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            ResetBeep();
            if (recorder != null && (recorder.IsActive || recorder.IsFinishing))
            {
                StopRecording();
                if (recorder != null && recorder.IsFinishing)
                {
                    DialogResult r = MessageBox.Show(this,
                        "Запись CSV ещё не завершена. Закрыть приложение и рискнуть потерей хвоста файла?",
                        "Незавершённая запись", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (r != DialogResult.Yes)
                    {
                        e.Cancel = true;
                        if (!uiTimer.Enabled) uiTimer.Start();
                        if (playbackActive && !playbackTimer.Enabled) playbackTimer.Start();
                        return;
                    }
                }
            }
            uiTimer.Stop();
            playbackTimer.Stop();
            uiTimer.Dispose();
            playbackTimer.Dispose();
            if (session != null) session.Stop();
            if (syntheticReader != null) syntheticReader.Stop();
            if (syntheticTransport != null) syntheticTransport.Close();
            StopHid(); // симметричная отписка + очистка lastHid (DIA-08)
        }
    }

}
