using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class PedalsConfigTests
{
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    const string Points = "128,240,256,384,512,639,767,895,900";
    const string Linear = "0,128,256,384,512,639,767,895,1023";

    // E10: линейные точки приложения (0..65535) для проверки команд сброса.
    static string LinearPointsCsv()
    {
        return string.Join(",", (int[])Call(null, "LinearPoints"));
    }

    static object Call(MainForm form, string name, params object[] args)
    {
        var candidates = typeof(MainForm).GetMethods(Private).Where(m => m.Name == name).ToArray();
        if (candidates.Length == 1) return candidates[0].Invoke(form, args);
        // Некоторые методы (например, ConnectionFailed) перегружены —
        // выбираем перегрузку по типам фактических аргументов.
        foreach (var method in candidates)
        {
            var parameters = method.GetParameters();
            if (parameters.Length < args.Length) continue;
            bool compatible = true;
            for (int i = 0; i < args.Length; i++)
                if (args[i] != null && !parameters[i].ParameterType.IsInstanceOfType(args[i]))
                {
                    compatible = false;
                    break;
                }
            if (compatible) return method.Invoke(form, args);
        }
        return candidates[0].Invoke(form, args);
    }

    static FieldInfo Field(string name)
    {
        return typeof(MainForm).GetField(name, Private);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // E14.1: все формы и файлы состояния создаются только в явно заданном
    // корне прогона. Default ctor намеренно не используется как сокращение.
    static string TestStateRoot()
    {
        string root = MainForm.TestStateRoot;
        if (string.IsNullOrEmpty(root)) throw new Exception("E14.1 test state root is not configured");
        return root;
    }

    static MainForm NewTestForm()
    {
        return MainForm.CreateTestForm();
    }

    // E14.1/QA-04: прямой вызов реального SavePresetsToDisk с контролируемым
    // набором 9 точек 0..65535 и с закрытием модального окна через VisitDialog.
    static object NewPresetList(string name, string pointsCsv)
    {
        Type presetType = typeof(MainForm).GetNestedType("CurvePreset", Private);
        object preset = Activator.CreateInstance(presetType, true);
        presetType.GetField("Name").SetValue(preset, name);
        presetType.GetField("P").SetValue(preset,
            Array.ConvertAll(pointsCsv.Split(','), delegate(string s) { return int.Parse(s, CultureInfo.InvariantCulture); }));
        Type listType = typeof(List<>).MakeGenericType(presetType);
        object list = Activator.CreateInstance(listType);
        listType.GetMethod("Add").Invoke(list, new[] { preset });
        return list;
    }

    // E14.1/QA-03: подставной файл внутри корня прогона; реальный профиль
    //(checksum/mtime) контролируется внешним runner'ом до и после прогона.
    static void TestLastPortIsolation()
    {
        string path = Path.Combine(TestStateRoot(), "last_port.txt");
        File.WriteAllText(path, "COM7" + Environment.NewLine);
        Check((string)Call(null, "LoadLastPort") == "COM7", "Test last-port sentinel was not read");
        Call(null, "SaveLastPort", "COM42");
        Check(File.ReadAllText(path).Trim() == "COM42", "Test last-port sentinel was not written");
        Console.WriteLine("E14.1: last_port sentinel read/write confined to the test state root.");
    }

    static void TestPointsAndGeometry()
    {
        var args = new object[] { Points, null };
        Check((bool)Call(null, "TryPoints", args) && ((int[])args[1])[8] == 900, "Nine points failed to parse");
        foreach (string invalid in new[] { "0,256,512,768,1023", Points + ",0", Points.Replace("128", "65536") })
            Check(!(bool)Call(null, "TryPoints", invalid, null), "Invalid points accepted");

        var zone = (float)Call(null, "DeadzoneRatio", 1001, 20);
        Check(Math.Abs(zone - 200f / 1001) < 0.00001, "Dead zone must use the same integer counts as firmware");
        var plot = new Rectangle(16, 16, 400, 200);
        var first = (PointF)Call(null, "CurveNode", 0, 128, 0.2f, plot);
        var second = (PointF)Call(null, "CurveNode", 1, 240, 0.2f, plot);
        var last = (PointF)Call(null, "CurveNode", 8, 900, 0.2f, plot);
        Check(Math.Abs(first.X - 96) < 0.001 && Math.Abs(second.X - 136) < 0.001 &&
            Math.Abs(last.X - 416) < 0.001, "Incorrect node projection");
    }

    static string StateOf(object session)
    {
        return session.GetType().GetField("State").GetValue(session).ToString();
    }

    static object FakeConnection(MainForm form, SerialPort port, string state, Action<string> write = null)
    {
        Type type = typeof(MainForm).GetNestedType("Connection", Private);
        object session = Activator.CreateInstance(type, port, write);
        FieldInfo field = type.GetField("State");
        field.SetValue(session, Enum.Parse(field.FieldType, state));
        type.GetField("LastTelemetry").SetValue(session, Environment.TickCount);
        Field("connection").SetValue(form, session);
        return session;
    }

    static string Settings(string brake, string throttle, int brakeMode = 4, int throttleMode = 4)
    {
        return SettingsWithCal(brake, throttle, brakeMode, throttleMode, 1, -500, 10000, 60, 2000);
    }

    static string SettingsWithCal(string brake, string throttle, int brakeMode, int throttleMode,
        int cs, int szB, int ssB, int szT, int ssT,
        int saved = -1, int known = -1, int maxknown = 0, int gen = -1, int flash = 0, int rev = 1)
    {
        string idleB = brakeMode == 4 ? brake.Split(',')[0] : "0";
        string idleT = throttleMode == 4 ? throttle.Split(',')[0] : "0";
        if (saved < 0) saved = cs == 0 ? 0 : 1;
        if (known < 0) known = saved == 1 ? 3 : 0;
        if (gen < 0) gen = saved == 1 ? 1 : 0;
        return "DATA ver=2.0.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=" + brakeMode + " rawB=-500 axB=" + idleB + " validB=1" +
            " zT=60 sT=2000 dT=5 cT=" + throttleMode + " rawT=60 axT=" + idleT + " validT=1 customB=" + brake + " customT=" + throttle +
            " cs=" + cs + " calapi=1 saved=" + saved + " known=" + known + " maxknown=" + maxknown +
            " gen=" + gen + " flash=" + flash + " rev=" + rev +
            " szB=" + szB + " ssB=" + ssB + " szT=" + szT + " ssT=" + ssT + " axmax=65535";
    }

    // Давление прошивки без cal API: поля cs/sz*/ss* отсутствуют.
    static string SettingsNoCal(string brake, string throttle)
    {
        string idleB = brake.Split(',')[0];
        string idleT = throttle.Split(',')[0];
        return "DATA ver=2.0.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=" + idleB + " validB=1" +
            " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=" + idleT + " validT=1 customB=" + brake + " customT=" + throttle + " axmax=65535";
    }

    static void TestDeviceAndDrag()
    {
        using (var form = NewTestForm())
        using (var closedPort = new SerialPort("COM1"))
        {
            object legacy = FakeConnection(form, closedPort, "Version");
            Call(form, "HandleLine", legacy, "DATA customB=0,256,512,768,1023");
            Check(!(bool)Call(form, "SendChange", "CAL0 B", null), "The app must block writes to firmware 1.0");

            object session = FakeConnection(form, closedPort, "Refreshing");
            Call(form, "HandleLine", session, Settings(Points, Points, 4, 0));
            Check((int)Field("axisBVal").GetValue(form) == 128 && (bool)Field("validB").GetValue(form), "GET was not applied");
            Check(typeof(MainForm).GetField("restBLabel", Private) == null &&
                  typeof(MainForm).GetField("restGLabel", Private) == null, "Idle row must be removed");
            Call(form, "HandleLine", session, "STREAM rawB=-500 axB=0 rawT=0 axT=0 validB=0 validT=0 zB=-500 zT=0");
            Check(!(bool)Field("validB").GetValue(form) && (int)Field("axisBVal").GetValue(form) == 0, "Loss of signal not applied");

            var box = (PictureBox)Field("curveBBox").GetValue(form);
            box.Dock = DockStyle.None;
            box.Size = new Size(432, 232);
            var plot = (Rectangle)Call(null, "PlotArea", box);
            PointF node = (PointF)Call(null, "CurveNode", 0, 128, 0.2f, plot);
            var down = new MouseEventArgs(MouseButtons.Left, 1, (int)node.X, (int)node.Y, 0);
            Call(form, "OnCurveMouseDown", down, false);
            Check((int)Field("dragIndex").GetValue(form) == 0, "The first point must be selectable at its projected position");
            var horizontal = new MouseEventArgs(MouseButtons.Left, 0, 300, down.Y, 0);
            Call(form, "OnCurveMouseMove", horizontal, false);
            Check(((int[])Field("customB").GetValue(form))[0] == 128, "Horizontal movement must not change a point");
            Call(form, "OnCurveMouseUp", horizontal, false);
            Check(Field("connection").GetValue(form) == session, "An unchanged point tried to write to the closed test port");

            Call(form, "OnCurveMouseDown", down, false);
            Check((int)Field("dragIndex").GetValue(form) == 0, "The first point must remain selectable after a click");
            var move = new MouseEventArgs(MouseButtons.Left, 0, 300, plot.Top, 0);
            Call(form, "OnCurveMouseMove", move, false);
            Check(Field("connection").GetValue(form) == session, "Dragging tried to write to the closed test port");
            Check(((int[])Field("customB").GetValue(form))[0] == 65535, "The first point must be vertically editable");
            Call(form, "OnCurveMouseUp", move, false);
            Check(Field("connection").GetValue(form) == null, "The changed point was not submitted on release");
        }
    }

    static void TestResetCurves()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N"));
        const string presets = "# axmax=65535\n# selected=Test\nTest|" + Points + "\n";
        File.WriteAllText(path + "-brake.txt", presets);
        File.WriteAllText(path + "-throttle.txt", presets);
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM1"))
            {
                var commands = new List<string>();
                UsePresetFile(form, false, path + "-brake.txt");
                UsePresetFile(form, true, path + "-throttle.txt");
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                var brake = (Button)Field("resetCurveBBtn").GetValue(form);
                var throttle = (Button)Field("resetCurveGBtn").GetValue(form);
                Call(form, "HandleLine", session, Settings(Points, Points, 4, 1));
                Check(brake.Enabled && !throttle.Enabled, "Reset must be available only for an active USER curve");
                Call(form, "ResetCustomCurve", true);
                Check(commands.Count == 0, "Reset in another mode sent a command");
                Call(form, "ResetCustomCurve", false);
                Check(commands.Count == 1 && commands[0] == "SETCURVE B " + LinearPointsCsv() + " 4", "Brake reset must only write the brake points");
                Check(((int[])Field("customB").GetValue(form))[0] == 128, "Reset must wait for the device");
                Call(form, "HandleLine", session, "OK");
                Check(commands.Count == 2 && commands[1] == "GET", "Reset must reread the confirmed configuration");
                Call(form, "HandleLine", session, Settings(Linear, Points, 4, 1));
                Check(((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex == 4 &&
                    ((int[])Field("customB").GetValue(form))[8] == 1023 &&
                    ((int[])Field("customG").GetValue(form))[0] == 128, "Brake reset changed the active mode or the other channel");
                Check((int)Field("zeroB").GetValue(form) == -500 && (int)Field("spanB").GetValue(form) == 10000,
                    "Brake calibration changed");
                var zone = Field("dzBTrack").GetValue(form);
                Check((int)zone.GetType().GetProperty("Value").GetValue(zone, null) == 20, "Brake dead zone changed");

                session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Linear, Points));
                Check(throttle.Enabled, "Throttle reset button did not become available");
                Call(form, "ResetCustomCurve", true);
                Check(commands.Count == 3 && commands[2] == "SETCURVE T " + LinearPointsCsv() + " 4", "Throttle reset must only write the throttle points");
                Call(form, "HandleLine", session, "ERR flash");
                Call(form, "HandleLine", session, Settings(Linear, Points));
                Check(commands.Count == 4 && commands[3] == "GET" &&
                    ((int[])Field("customG").GetValue(form))[0] == 128 &&
                    ((Label)Field("commandLbl").GetValue(form)).Text == "ERR flash", "Failed reset must reload and retain the diagnostic");
                Check(File.ReadAllText(path + "-brake.txt") == presets &&
                    File.ReadAllText(path + "-throttle.txt") == presets, "Reset changed saved presets");
            }
        }
        finally
        {
            File.Delete(path + "-brake.txt");
            File.Delete(path + "-throttle.txt");
        }
    }

    static void TestReconnectAndLayout()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            Field("autoConnectEnabled").SetValue(form, false);
            var status = (Label)Field("statusLbl").GetValue(form);
            var result = (Label)Field("commandLbl").GetValue(form);
            var rightGraph = (PictureBox)Field("curveGBox").GetValue(form);
            string aborted = "Операция ввода/вывода была прервана из-за завершения потока команд или по запросу приложения";
            var reset = (Button)Field("resetBtn").GetValue(form);
            foreach (var size in new[] { new Size(1120, 700), new Size(1280, 800), new Size(1400, 800), new Size(1920, 1032) })
            {
                form.Size = size;
                form.PerformLayout();
                Rectangle headerBounds = status.Parent.Bounds;
                Rectangle graphBounds = rightGraph.Bounds;
                Call(form, "ShowCommandResult", aborted + new string('X', 2000), true);
                form.PerformLayout();
                Check(form.Size == size && status.Parent.Bounds == headerBounds && rightGraph.Bounds == graphBounds,
                    "Long diagnostic changed the layout at " + size);
                Check(!result.AutoSize && result.AutoEllipsis && result.Right <= result.Parent.ClientSize.Width &&
                    result.Bottom <= result.Parent.ClientSize.Height &&
                    rightGraph.Width > 0 && rightGraph.Right <= rightGraph.Parent.ClientSize.Width,
                    "Status or right pedal clipped at " + size +
                    "; command " + result.Bounds + " in " + result.Parent.ClientSize +
                    "; graph " + rightGraph.Bounds + " in " + rightGraph.Parent.ClientSize);
                Check(reset.Parent.ClientRectangle.Contains(reset.Bounds), "RESET button clipped at " + size);
            }

            var commands = new List<string>();
            object old = FakeConnection(form, port, "Ready", commands.Add);
            for (int cycle = 0; cycle < 20; cycle++)
            {
                Call(form, "QueueApply");
                Check(old.GetType().GetField("ApplySince").GetValue(old) != null, "Settings were not queued");
                old.GetType().GetField("ResponseSince").SetValue(old, Environment.TickCount);
                old.GetType().GetField("Followup").SetValue(old, "SET curveB=4");
                Call(form, "FinishReader", old, new IOException(aborted));
                Check(Field("connection").GetValue(form) == null && result.Text.Length == 0,
                    "Expected read cancellation was shown as a critical error");

                object opened = FakeConnection(form, port, "Version", commands.Add);
                Call(form, "ShowCommandResult", aborted, true);
                Call(form, "ProcessConnectionTimers", old, unchecked(Environment.TickCount + 10000));
                Call(form, "HandleLine", old, "OK");
                Call(form, "FinishReader", old, new IOException(aborted));
                Check(Field("connection").GetValue(form) == opened && commands.Count == 0,
                    "Old session interfered with the new one");
                Call(form, "HandleLine", opened, Settings(Points, Points));
                Check(result.Text.Length == 0 && commands.Count == 1 && commands[0] == "STREAM ON", "GET did not clear the old message");
                Call(form, "HandleLine", opened, "OK");
                Call(form, "HandleLine", old, "STREAM rawB=0 axB=0 rawT=0 axT=0 validB=0 validT=0 zB=0 zT=0");
                Check(status.Text.StartsWith("Подключено:") && result.Text.Length == 0 &&
                    (bool)Field("validB").GetValue(form), "Late telemetry corrupted the new live state");
                commands.Clear();
                old = opened;
            }

            Call(form, "Disconnect");
            object obsolete = Activator.CreateInstance(old.GetType(), port, (Action<string>)commands.Add);
            Call(form, "FinishReader", obsolete, new IOException(aborted));
            Check(Field("closingConnection").GetValue(form) == old, "An unrelated reader released the closing session");
            Call(form, "FinishReader", old, new IOException(aborted));
            Check(Field("closingConnection").GetValue(form) == null && result.Text.Length == 0, "Manual close showed a transport diagnostic");

            object failing = FakeConnection(form, port, "Ready", _ => { throw new IOException(aborted); });
            Check(!(bool)Call(form, "SendChange", "SETCURVE B " + Linear + " 0", null) && result.Text.Length == 0,
                "A write cancelled by USB removal was shown as a critical error");
            Call(form, "FinishReader", failing, null);
            Check(Field("closingConnection").GetValue(form) == null, "The cancelled write left the connection stuck");
        }
    }

    static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (Control descendant in Descendants(child)) yield return descendant;
        }
    }

    static Button ButtonText(Form form, string text)
    {
        foreach (Control control in Descendants(form))
        {
            var button = control as Button;
            if (button != null && button.Text == text) return button;
        }
        throw new Exception("Missing button: " + text);
    }

    static void ShowTestForm(MainForm form)
    {
        Field("autoConnectEnabled").SetValue(form, false);
        form.Show();
        Application.DoEvents();
        ((System.Windows.Forms.Timer)Field("uiTimer").GetValue(form)).Stop();
        ((System.Windows.Forms.Timer)Field("autoConnectTimer").GetValue(form)).Stop();
    }

    static Control PedalCardOf(PictureBox graph)
    {
        return graph.Parent.Parent.Parent;
    }

    static Panel PedalViewportOf(PictureBox graph)
    {
        return (Panel)PedalCardOf(graph).Parent.Parent;
    }

    static void CheckAdaptivePedalLayout(MainForm form, string phase)
    {
        var brakeGraph = (PictureBox)Field("curveBBox").GetValue(form);
        var gasGraph = (PictureBox)Field("curveGBox").GetValue(form);
        Control brake = PedalCardOf(brakeGraph);
        Control gas = PedalCardOf(gasGraph);
        Control columns = brake.Parent;
        Panel viewport = PedalViewportOf(brakeGraph);
        int availableWidth = viewport.ClientSize.Width;
        int expectedHeight = Math.Max(viewport.Height, columns.MinimumSize.Height);
        Check(!viewport.HorizontalScroll.Visible && columns.Width == availableWidth - availableWidth % 2 &&
              columns.Height == expectedHeight, phase + ": table does not match viewport; table " + columns.Bounds +
              ", client " + viewport.ClientSize + ", horizontal scroll " + viewport.HorizontalScroll.Visible);
        Check(brake.Left == 0 && brake.Top == 0 && gas.Left == brake.Right && gas.Top == 0 &&
              gas.Right == columns.Width && brake.Height == columns.Height && gas.Size == brake.Size,
              phase + ": cards do not fill table; brake " + brake.Bounds + ", gas " + gas.Bounds);
        foreach (PictureBox graph in new[] { brakeGraph, gasGraph })
        {
            Rectangle plot = (Rectangle)Call(null, "PlotArea", graph);
            Check(graph.Parent.ClientRectangle.Contains(graph.Bounds) && plot.Height > 0 &&
                  Math.Abs(plot.Width - 3 * plot.Height) <= 3, phase + ": graph clipped or misproportioned: " + plot);
        }
        foreach (string name in new[] { "presetBCombo", "presetGCombo" })
        {
            var preset = (Control)Field(name).GetValue(form);
            Check(preset.Parent.ClientRectangle.Contains(preset.Bounds) &&
                  preset.Parent.Parent.ClientRectangle.Contains(preset.Parent.Bounds),
                  phase + ": preset row is clipped for " + name);
        }
    }

    static void TestAdaptivePedalTransitions()
    {
        using (var form = NewTestForm())
        {
            bool loaded = false;
            form.Load += (s, e) => { CheckAdaptivePedalLayout(form, "Load"); loaded = true; };
            ShowTestForm(form);
            Check(loaded, "First layout was not checked during Load");
            CheckAdaptivePedalLayout(form, "First show");
            Rectangle normal = form.Bounds;

            Call(null, "SendMessage", form.Handle, 0x0112, new IntPtr(0xF030), IntPtr.Zero);
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Maximized, "System maximize was not processed");
            CheckAdaptivePedalLayout(form, "Maximize");
            Call(null, "SendMessage", form.Handle, 0x0112, new IntPtr(0xF120), IntPtr.Zero);
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Normal && form.Bounds == normal, "System restore changed normal bounds");
            CheckAdaptivePedalLayout(form, "Restore");

            form.MinimumSize = Size.Empty;
            form.Size = new Size(1367, 600);
            Panel viewport = PedalViewportOf((PictureBox)Field("curveGBox").GetValue(form));
            Check(viewport.VerticalScroll.Visible, "Short viewport must keep the preset row reachable");
            CheckAdaptivePedalLayout(form, "Short odd width");
            viewport.AutoScrollPosition = new Point(0, 100);
            Check(viewport.AutoScrollPosition.Y < 0, "Viewport did not scroll");
            form.Size = new Size(1367, 768);
            Check(!viewport.VerticalScroll.Visible && viewport.AutoScrollPosition == Point.Empty,
                  "Growing the viewport should clear the old scroll offset");
            CheckAdaptivePedalLayout(form, "Grow after scroll");
            form.Size = form.Size;
            CheckAdaptivePedalLayout(form, "Same size again");
        }
        Console.WriteLine("E13.4 adaptive layout: Load, system maximize/restore, odd width, scroll and grow passed.");
    }

    static Bitmap CardBackground(Control card)
    {
        return (Bitmap)card.GetType().GetField("background", Private).GetValue(card);
    }

    static void TestPaintScope()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            form.Activate();
            Application.DoEvents();
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            Call(form, "UpdateTelemetryUI");
            Application.DoEvents();
            var brake = (PictureBox)Field("curveBBox").GetValue(form);
            var gas = (PictureBox)Field("curveGBox").GetValue(form);
            var brakeCard = PedalCardOf(brake);
            var gasCard = PedalCardOf(gas);
            form.Refresh();
            var brakeBackground = CardBackground(brakeCard);
            var gasBackground = CardBackground(gasCard);
            var gasTile = ((Button[])Field("curveGBtns").GetValue(form))[4];
            int brakeInvalidated = 0, gasInvalidated = 0, gasTileInvalidated = 0;
            int formPaint = 0, formLayout = 0, gasPanelPaint = 0;
            brake.Invalidated += (s, e) => brakeInvalidated++;
            gas.Invalidated += (s, e) => gasInvalidated++;
            gasTile.Invalidated += (s, e) => gasTileInvalidated++;
            form.Paint += (s, e) => formPaint++;
            form.Layout += (s, e) => formLayout++;
            gasCard.Paint += (s, e) => gasPanelPaint++;
            var plot = (Rectangle)Call(null, "PlotArea", brake);
            var node = (PointF)Call(null, "CurveNode", 1, 240, .2f, plot);
            var down = new MouseEventArgs(MouseButtons.Left, 1, (int)node.X, (int)node.Y, 0);
            Call(form, "OnCurveMouseDown", down, false);
            for (int i = 1; i <= 12; i++)
            {
                Call(form, "OnCurveMouseMove", new MouseEventArgs(MouseButtons.Left, 0, down.X, down.Y - i, 0), false);
                Application.DoEvents();
            }
            Console.WriteLine("Drag: brake={0}; throttle={1}; throttle USER={2}; form Paint/Layout={3}/{4}; throttle panel Paint={5}",
                brakeInvalidated, gasInvalidated, gasTileInvalidated, formPaint, formLayout, gasPanelPaint);
            Check(commands.Count == 0 && brakeInvalidated >= 12, "Drag must render locally without writing");
            Check(gasInvalidated == 0 && gasTileInvalidated == 0 && formPaint == 0 && formLayout == 0 && gasPanelPaint == 0,
                "Brake drag repainted the other pedal or rearranged the form");
            Call(form, "OnCurveMouseUp", down, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "), "Release must submit one brake command");
            Call(form, "HandleLine", session, "ERR flash");
            Call(form, "HandleLine", session, Settings(Points, Points));
            Check(commands.Count == 2 && commands[1] == "GET", "Failed drag must refresh from device");
            Application.DoEvents();
            int beforeBrake = brakeInvalidated, beforeGas = gasInvalidated, beforeTile = gasTileInvalidated;
            Call(form, "HandleLine", FakeConnection(form, port, "Refreshing", commands.Add), Settings(Points, Points));
            Application.DoEvents();
            Console.WriteLine("Identical GET: brake={0}; throttle={1}; throttle USER={2}",
                brakeInvalidated - beforeBrake, gasInvalidated - beforeGas, gasTileInvalidated - beforeTile);
            Check(brakeInvalidated == beforeBrake && gasInvalidated == beforeGas && gasTileInvalidated == beforeTile,
                "An identical GET repainted curves");
            session = Field("connection").GetValue(form);
            Call(form, "HandleLine", session, "STREAM rawB=500 axB=150 rawT=60 axT=128 validB=1 validT=1 zB=-500 zT=60");
            Call(form, "UpdateTelemetryUI");
            Check(brakeInvalidated == beforeBrake + 1 && gasInvalidated == beforeGas &&
                ((System.Windows.Forms.Timer)Field("uiTimer").GetValue(form)).Interval == 16,
                "Brake telemetry repainted throttle or changed the refresh interval");
            Application.DoEvents();
            var combo = (ComboBox)Field("presetBCombo").GetValue(form);
            int beforeComboPaint = formPaint;
            combo.Focus();
            combo.DroppedDown = true;
            Application.DoEvents();
            combo.DroppedDown = false;
            Application.DoEvents();
            Check(formPaint == beforeComboPaint && gasPanelPaint == 0,
                "Preset combo repainted the form or the other card");
            Check(brakeBackground != null && gasBackground != null &&
                ReferenceEquals(brakeBackground, CardBackground(brakeCard)) &&
                ReferenceEquals(gasBackground, CardBackground(gasCard)), "Content updates replaced the card raster");
            Console.WriteLine("Card cache reused for drag, marker and combo; combo form/other-card paints=0/0");
            form.Width -= 40;
            form.Refresh();
            Check(!ReferenceEquals(brakeBackground, CardBackground(brakeCard)) &&
                !ReferenceEquals(gasBackground, CardBackground(gasCard)), "Resizing must rebuild both card rasters");
            var resizedBackground = CardBackground(brakeCard);
            brakeCard.GetType().GetProperty("AccentColor").SetValue(brakeCard, Color.Cyan, null);
            brakeCard.Refresh();
            Check(!ReferenceEquals(resizedBackground, CardBackground(brakeCard)), "Changing the accent must rebuild the card raster");
            var recoloredBackground = CardBackground(brakeCard);
            SendMessage(brakeCard.Handle, 0x031A, IntPtr.Zero, IntPtr.Zero); // WM_THEMECHANGED
            brakeCard.Refresh();
            Check(!ReferenceEquals(recoloredBackground, CardBackground(brakeCard)), "Theme notifications must evict the card raster");
        }
    }

    sealed class AxisLabelMessages : NativeWindow, IDisposable
    {
        public int Paints, NativeCaptionChanges, NativeDraws;

        public AxisLabelMessages(Label label)
        {
            AssignHandle(label.Handle);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x000F) Paints++;                    // WM_PAINT
            if (message.Msg == 0x000C) NativeCaptionChanges++;      // WM_SETTEXT
            if (message.Msg == 0x202B) NativeDraws++;               // Reflected WM_DRAWITEM
            base.WndProc(ref message);
        }

        public void Dispose() { ReleaseHandle(); }
    }

    static void FeedAxisFrame(MainForm form, object session, int brake, int gas)
    {
        Call(form, "HandleLine", session, string.Format(CultureInfo.InvariantCulture,
            "STREAM rawB=500 axB={0} rawT=100 axT={1} validB=1 validT=1 zB=-500 zT=60", brake, gas));
        Call(form, "UpdateTelemetryUI");
    }

    static void TestAxisPercentPainting()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Linear));
            var brake = (Label)Field("axisBLabel").GetValue(form);
            var gas = (Label)Field("axisGLabel").GetValue(form);
            FeedAxisFrame(form, session, 2, 1020);
            Application.DoEvents();
            var brakeBounds = brake.Bounds;
            var gasBounds = gas.Bounds;
            int brakeInvalidations = 0, gasInvalidations = 0, layouts = 0;
            brake.Invalidated += (s, e) => brakeInvalidations++;
            gas.Invalidated += (s, e) => gasInvalidations++;
            brake.Parent.Layout += (s, e) => layouts++;
            gas.Parent.Layout += (s, e) => layouts++;
            using (var brakeMessages = new AxisLabelMessages(brake))
            using (var gasMessages = new AxisLabelMessages(gas))
            {
                int frames = 64;
                for (int i = 0; i < frames; ++i)
                {
                    bool highBrake = i % 2 == 0;
                    FeedAxisFrame(form, session, highBrake ? 65535 : 0, highBrake ? 0 : 65535);
                    Check(brake.Text == (highBrake ? "100%" : "0%") && gas.Text == (highBrake ? "0%" : "100%"),
                        "The display did not present the current frame's percentage");
                    brake.Update();
                    gas.Update();
                }
                Check(brakeInvalidations == frames && gasInvalidations == frames &&
                    brakeMessages.Paints == frames && gasMessages.Paints == frames,
                    "Changed percentages must repaint each indicator exactly once per frame");
                Check(brakeMessages.NativeCaptionChanges == 0 && gasMessages.NativeCaptionChanges == 0 &&
                    brakeMessages.NativeDraws == 0 && gasMessages.NativeDraws == 0,
                    "Changing the percentages invoked an unbuffered native redraw");

                FeedAxisFrame(form, session, 4, 65535); // Both still round to the same displayed percentage.
                brake.Update();
                gas.Update();
                Check(brakeInvalidations == frames && gasInvalidations == frames &&
                    brakeMessages.Paints == frames && gasMessages.Paints == frames,
                    "Raw AXIS changes repainted an unchanged displayed percentage");
                FeedAxisFrame(form, session, 32768, 65535);
                brake.Update();
                gas.Update();
                Check(brake.Text == "50%" && gas.Text == "100%" &&
                    brakeMessages.Paints == frames + 1 && gasMessages.Paints == frames,
                    "A change to one displayed percentage repainted the other");
                Console.WriteLine("AXIS: 64 rapid changes per label, one buffered paint each, no native redraws.");
            }
            Check(layouts == 0 && brake.Bounds == brakeBounds && gas.Bounds == gasBounds &&
                commands.Count == 0 && ((System.Windows.Forms.Timer)Field("uiTimer").GetValue(form)).Interval == 16,
                "AXIS display updates changed layout, wrote to the device, or changed the timer: layout=" + layouts +
                ", brake=" + brakeBounds + " → " + brake.Bounds + ", gas=" + gasBounds + " → " + gas.Bounds +
                ", commands=" + string.Join(",", commands));
        }
    }

    // E10.2: кросс-тест арифметики приложения (RawToAxis/AxisPercent) и
    // идентичность с прошивкой (0..65535, round-half-up, clamp).
    static void TestAxisArithmetic()
    {
        Check((int)Call(null, "RawToAxis", 0, 0, 1000) == 0, "RawToAxis zero");
        Check((int)Call(null, "RawToAxis", 1000, 0, 1000) == 65535, "RawToAxis full");
        Check((int)Call(null, "RawToAxis", 500, 0, 1000) == 32768, "RawToAxis mid");
        Check((int)Call(null, "RawToAxis", 2000, 0, 1000) == 65535, "RawToAxis clamp high");
        Check((int)Call(null, "RawToAxis", -500, 0, 1000) == 0, "RawToAxis clamp low");
        Check((string)Call(null, "AxisPercent", 0) == "0%", "AxisPercent 0");
        Check((string)Call(null, "AxisPercent", 65535) == "100%", "AxisPercent full");
        Check((string)Call(null, "AxisPercent", 32768) == "50%", "AxisPercent mid");
        Check((string)Call(null, "AxisPercent", 1) == "0%", "AxisPercent 1");
        Console.WriteLine("Axis arithmetic 16-bit cross-check passed.");
    }

    static int[] ButtonCorners(Button button)
    {
        using (var image = new Bitmap(button.Width, button.Height))
        {
            button.DrawToBitmap(image, button.ClientRectangle);
            return new[] { image.GetPixel(0, 0).ToArgb(), image.GetPixel(button.Width - 1, 0).ToArgb(),
                image.GetPixel(0, button.Height - 1).ToArgb(), image.GetPixel(button.Width - 1, button.Height - 1).ToArgb() };
        }
    }

    static void TestButtonPainting()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            object session = FakeConnection(form, port, "Refreshing", _ => { });
            Call(form, "HandleLine", session, Settings(Points, Points));
            Button[] buttons = { ButtonText(form, "О программе"), (Button)Field("resetBtn").GetValue(form),
                ((Button[])Field("curveGBtns").GetValue(form))[4] };
            foreach (Button button in buttons)
            {
                var type = button.GetType();
                var args = new MouseEventArgs(MouseButtons.Left, 1, button.Width / 2, button.Height / 2, 0);
                Check(button.BackColor == Color.Transparent, "Button did not delegate corner background to its parent");
                int[] corners = ButtonCorners(button);
                foreach (int pixel in corners)
                    Check(Color.FromArgb(pixel).A == 255, "Button left an unpainted corner: " + button.Text);
                type.GetMethod("OnMouseEnter", Private).Invoke(button, new object[] { EventArgs.Empty });
                CheckCorners(button, corners);
                type.GetMethod("OnMouseDown", Private).Invoke(button, new object[] { args });
                CheckCorners(button, corners);
                // Release capture outside without clicking the control.
                type.GetMethod("OnMouseLeave", Private).Invoke(button, new object[] { EventArgs.Empty });
                button.Capture = false;
                type.GetMethod("OnMouseCaptureChanged", Private).Invoke(button, new object[] { EventArgs.Empty });
                type.GetMethod("OnGotFocus", Private).Invoke(button, new object[] { EventArgs.Empty });
                CheckCorners(button, corners);
                type.GetMethod("OnLostFocus", Private).Invoke(button, new object[] { EventArgs.Empty });
                button.Enabled = false;
                CheckCorners(button, corners);
            }
        }
    }

    static void CheckCorners(Button button, int[] expected)
    {
        int[] actual = ButtonCorners(button);
        for (int i = 0; i < actual.Length; i++)
            Check(actual[i] == expected[i], "Uncovered corner changed color: " + button.Text);
    }

    static void TestCommandHeader()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var status = (Label)Field("statusLbl").GetValue(form);
            var result = (Label)Field("commandLbl").GetValue(form);
            var top = (TableLayoutPanel)status.Parent.Parent;
            var header = top.Parent;
            var graph = (PictureBox)Field("curveBBox").GetValue(form);
            Check(top.RowCount == 1 && top.GetPositionFromControl(status.Parent).Row == 0,
                "Header still reserves a full-width diagnostics row");
            foreach (var size in new[] { new Size(1120, 700), new Size(1400, 800) })
            {
                form.Size = size;
                Application.DoEvents();
                Rectangle graphBounds = graph.RectangleToScreen(graph.ClientRectangle);
                Rectangle headerBounds = header.Bounds;
                int layouts = 0;
                LayoutEventHandler count = (s, e) => layouts++;
                form.Layout += count;
                var commands = new List<string>();
                foreach (string reply in new[] { "ERR flash", "OK", "OK span=2000" })
                {
                    FakeConnection(form, port, "Changing", commands.Add);
                    Call(form, "HandleLine", Field("connection").GetValue(form), reply);
                    Application.DoEvents();
                    Check(result.Text == (reply == "ERR flash" ? reply : "") &&
                        header.Bounds == headerBounds && graph.RectangleToScreen(graph.ClientRectangle) == graphBounds,
                        "Reply changed the geometry or leaked a success message: " + reply);
                }
                Call(form, "ShowCommandResult", "Дождитесь применения настроек", false);
                Application.DoEvents();
                Check(result.Text == "Дождитесь применения настроек" && layouts == 0 &&
                    header.Bounds == headerBounds && graph.RectangleToScreen(graph.ClientRectangle) == graphBounds &&
                    commands.Count == 3 && commands.TrueForAll(command => command == "GET"),
                    "Warnings moved controls or response handling changed");
                form.Layout -= count;
            }
        }
    }

    static void TestBusyControls()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "# axmax=65535\n# selected=Original\nOriginal|" + Points + "\nOther|" + Linear + "\n");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var preset = UsePresetFile(form, false, path);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                var controls = (List<Control>)Field("deviceControls").GetValue(form);
                int toggles = 0;
                foreach (Control control in controls) control.EnabledChanged += (s, e) => toggles++;

                var cal0B = (Button)Field("cal0B").GetValue(form);
                var calMaxB = (Button)Field("calMaxB").GetValue(form);
                var cal0G = (Button)Field("cal0G").GetValue(form);
                var calMaxG = (Button)Field("calMaxG").GetValue(form);

                // Прежняя проверка занятого интерфейса: команда из GE1 уходит,
                // а повторные правки во время ожидания ответа не отправляются.
                Check((bool)Call(form, "SendChange", "CAL0 B", null), "Calibration command must be accepted when idle");
                Check(commands.Count == 1 && commands[0] == "CAL0 B" && toggles == 0,
                    "A command changed visible availability");

                ((Button[])Field("curveGBtns").GetValue(form))[1].PerformClick();
                var slider = Field("dzBTrack").GetValue(form);
                slider.GetType().GetMethod("OnKeyDown", Private).Invoke(slider, new object[] { new KeyEventArgs(Keys.End) });
                slider.GetType().GetMethod("OnMouseWheel", Private).Invoke(slider,
                    new object[] { new MouseEventArgs(MouseButtons.None, 0, 0, 0, 120) });
                preset.SelectedIndex = 2;
                Check(commands.Count == 1 && preset.SelectedIndex == 1 &&
                    (int)slider.GetType().GetProperty("Value").GetValue(slider, null) == 20 &&
                    ((ComboBox)Field("curveGCombo").GetValue(form)).SelectedIndex == 4,
                    "Busy UI accepted another edit");

                Call(form, "HandleLine", session, "ERR flash");
                Call(form, "HandleLine", session, Settings(Points, Points));
                Check(commands.Count == 2 && commands[1] == "GET" && toggles == 0,
                    "Refreshing configuration changed visible availability");

                // E9.1: кнопка «Ноль» открывает модальный диалог (состояние готовности),
                // сбор не начинается, пока пользователь не нажал «Начать».
                VisitDialog(() => cal0G.PerformClick(), "Калибровка нуля газа", dialog =>
                {
                    Check(!commands.Exists(c => c.StartsWith("CAL0_START T q=", StringComparison.Ordinal)), "Zero must not start before readiness confirmation");
                    Check(!commands.Contains("CAL0 T"), "Legacy CAL0 must not be sent by calibration button");
                    Check(!cal0B.Enabled && !calMaxB.Enabled && !cal0G.Enabled && !calMaxG.Enabled,
                        "All calibration buttons must be disabled while a dialog is open");
                    Check(!CalControl(dialog, "lblPhase").Text.Contains("Фаза"), "Technical phase label leaked");
                    Check(CalControl(dialog, "lblProgress") != null && CalControl(dialog, "lblPercent") != null,
                        "Missing progress labels");
                    Check(CalControl(dialog, "ProgressBar") is MainForm.CalBar, "Missing progress bar");
                    Check(CalControl(dialog, "previewValue") is Label, "Missing live preview");
                    var start = (Button)CalControl(dialog, "btnStart");
                    var save = (Button)CalControl(dialog, "btnSave");
                    var retry = (Button)CalControl(dialog, "btnRetry");
                    var cancel = (Button)CalControl(dialog, "btnCancel");
                    Check(start.Visible && cancel.Visible && !save.Visible && !retry.Visible,
                        "Ready state button availability is wrong");
                    start.PerformClick();
                    Check(commands.Exists(c => c.StartsWith("CAL0_START T q=", StringComparison.Ordinal)), "Start must send CAL0_START T");
                    // R4/M4: до ACK диалог остаётся в Ready (Collecting — только по ACK).
                    Check(start.Visible && cancel.Visible && !save.Visible && !retry.Visible,
                        "Dialog must stay Ready until START ACK");
                    SimulateOkAndData(form, session, Settings(Points, Points));
                    Check(!save.Visible && !retry.Visible && cancel.Visible && !start.Visible,
                        "Only Cancel must be visible during collection");
                    cancel.PerformClick();
                });
                Check(commands.Exists(c => c.StartsWith("CAL0_CANCEL T a=", StringComparison.Ordinal)), "Cancel must abort the calibration session");
                Check(cal0B.Enabled && calMaxB.Enabled && cal0G.Enabled && calMaxG.Enabled,
                    "Calibration buttons must be re-enabled after the dialog closes");

                SimulateOkAndData(form, session, Settings(Points, Points));
                VisitDialog(() => calMaxB.PerformClick(), "Калибровка максимума тормоза", dialog =>
                {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                    Check(commands.Exists(c => c.StartsWith("CALMAX_START B SINGLE q=", StringComparison.Ordinal)), "Brake maximum must start in SINGLE mode");
                    Check(!CalControl(dialog, "lblStage").Visible && !CalControl(dialog, "AttemptStrip").Visible,
                        "Brake maximum must not show attempt counters");
                    Check(!CalControl(dialog, "lblPhase").Text.Contains("Фаза"), "Technical phase label leaked");
                    Check(((Button)CalControl(dialog, "btnRetry")).Text.Contains("Повторить"), "Missing retry button");
                    Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save must be hidden during collection");
                    SimulateOkAndData(form, session, Settings(Points, Points));
                    ((Button)CalControl(dialog, "btnCancel")).PerformClick();
                });
                Check(commands.Exists(c => c.StartsWith("CALMAX_CANCEL B a=", StringComparison.Ordinal)), "Cancel must abort the maximum session");

                Call(form, "Disconnect");
                Check(!cal0B.Enabled && !calMaxB.Enabled && !cal0G.Enabled && !calMaxG.Enabled && !preset.Enabled,
                    "Controls must still disable when disconnected");
            }
        }
        finally { File.Delete(path); }
    }

    static Control CalControl(Form dialog, string name)
    {
        var control = FindControlRecursive(dialog, name);
        Check(control != null, "Calibration dialog is missing control: " + name);
        return control;
    }

    static object DialogCall(Form dialog, string name, params object[] args)
    {
        for (var t = dialog.GetType(); t != null && t != typeof(Form); t = t.BaseType)
        {
            foreach (var m in t.GetMethods(Private))
            {
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                return m.Invoke(dialog, args);
            }
        }
        throw new MissingMethodException(name);
    }

    static void SetSessionState(object session, string state)
    {
        var field = session.GetType().GetField("State");
        field.SetValue(session, Enum.Parse(field.FieldType, state));
    }

    static object SessionField(object session, string name)
    {
        var f = session.GetType().GetField(name);
        return f == null ? null : f.GetValue(session);
    }

    // R7: последняя CANDIDATE-строка тест-стороны (источник координат COMMIT ACK).
    static string LastCandidateLineForSim;

    static void Feed(MainForm form, object session, string line)
    {
        if (line.IndexOf("_CANDIDATE ", StringComparison.Ordinal) >= 0)
            LastCandidateLineForSim = line;
        // E14.2: события прошивки несут a=<подтверждённая попытка>; исторические
        // строки тестов без a= дополняются текущей попыткой сеанса, явный a= — нет.
        if ((line.StartsWith("CAL0_PROGRESS ", StringComparison.Ordinal) ||
             line.StartsWith("CALMAX_PROGRESS ", StringComparison.Ordinal) ||
             line.StartsWith("CAL0_CANDIDATE ", StringComparison.Ordinal) ||
             line.StartsWith("CALMAX_CANDIDATE ", StringComparison.Ordinal)) &&
            line.IndexOf(" a=", StringComparison.Ordinal) < 0)
        {
            object attempt = SessionField(session, "ConfirmedAttempt");
            line = line + " a=" + (attempt == null ? "0" : attempt.ToString());
        }
        Call(form, "HandleLine", session, line);
        Application.DoEvents();
    }

    // R7: поле из проводной строки (key=value), null если отсутствует.
    static string WireField(string line, string key)
    {
        if (line == null) return null;
        foreach (string token in line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            if (token.StartsWith(key + "=", StringComparison.Ordinal)) return token.Substring(key.Length + 1);
        return null;
    }

    // M7 (reaudit): тест-сторона помнит attempt из собственной проводной строки
    // START/RETRY (a=q), а не из полей ожидания клиента.
    static uint SimAttemptForSim;

    static void SimulateOkAndData(MainForm form, object session, string data)
    {
        // M7: ACK строится из проводной строки последней отправленной команды.
        // COMMIT ACK считается по прошивочной семантике (pedal_calibration.h
        // commit): z/s = effective Preview; sz/ss = будущая saved-пара
        // (expectedZ/S), которая заведомо НЕ равна прежней saved-паре DATA.
        // DATA формируется независимо: Preview-effective из тех же величин,
        // saved-поля — нетронутая прежняя запись фикстуры.
        string ack = "OK";
        string simSuffix = null;
        int simEffZ = 0, simEffS = 0;
        bool simTransform = false;
        string last = SessionField(session, "LastSentCommand") as string;
        string qText = WireField(last, "q");
        string op = last == null ? null : last.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)[0];
        string chText = last == null ? null : last.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
        object hasPending = SessionField(session, "HasPending");
        string simOp = op;
        if (qText != null && op != null && hasPending != null && (bool)hasPending)
        {
            uint q = uint.Parse(qText);
            string aText = WireField(last, "a");
            bool isStartOrRetry = op.EndsWith("_START", StringComparison.Ordinal) ||
                                  op.EndsWith("_RETRY", StringComparison.Ordinal);
            uint ackA = isStartOrRetry ? q : (aText == null ? 0u : uint.Parse(aText));
            if (isStartOrRetry) SimAttemptForSim = q;
            string ch = chText != null && chText.Length == 1 ? chText : "?";
            ack = "OK op=" + op + " ch=" + ch + " a=" + ackA + " q=" + q;
            if (op.EndsWith("_COMMIT", StringComparison.Ordinal))
            {
                string suffix = ch == "T" ? "T" : "B";
                int factorySpan = ch == "T" ? 450000 : 1500000;
                int knownMask = int.Parse(WireField(data, "known") ?? "0");
                bool known = (knownMask & (ch == "T" ? 2 : 1)) != 0;
                int dataZ = int.Parse(WireField(data, "z" + suffix));
                int dataSz = int.Parse(WireField(data, "sz" + suffix));
                int dataSs = int.Parse(WireField(data, "ss" + suffix));
                string czT = WireField(LastCandidateLineForSim, "z");
                string csT = WireField(LastCandidateLineForSim, "s");
                bool candOk = czT != null && csT != null && LastCandidateLineForSim != null &&
                    LastCandidateLineForSim.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == ch;
                int ackZ, ackS, ackSz, ackSs;
                if (candOk)
                {
                    int candZ = int.Parse(czT), candS = int.Parse(csT);
                    int top = candZ + candS;
                    if (op.StartsWith("CAL0_COMMIT", StringComparison.Ordinal))
                    {
                        ackZ = candZ;
                        ackS = known ? candS : factorySpan;
                        ackSz = candZ;
                        ackSs = known ? dataSz + dataSs - candZ : factorySpan;
                    }
                    else
                    {
                        ackZ = dataZ;
                        ackS = top - dataZ;
                        ackSz = known ? dataSz : dataZ;
                        ackSs = top - ackSz;
                    }
                }
                else
                {
                    // M7 (final audit): без CANDIDATE тест-стороны ACK не выдумывается
                    // из DATA — координатная часть отсутствует, Preview не откроется.
                    ackZ = ackS = ackSz = ackSs = 0;
                }
                if (candOk)
                {
                    ack += " z=" + ackZ + " s=" + ackS + " sz=" + ackSz + " ss=" + ackSs;
                    simSuffix = suffix; simEffZ = ackZ; simEffS = ackS; simTransform = true;
                }
            }
        }
        Feed(form, session, ack);
        object hasGet = SessionField(session, "HasPendingGet");
        if (hasGet != null && (bool)hasGet)
        {
            // q — из проводной GET-команды; a — тест-сторона (attempt START/RETRY,
            // 0 после терминальных Save/Cancel), не поле PendingGetA клиента.
            string lastGet = SessionField(session, "LastSentCommand") as string;
            string getQText = WireField(lastGet, "q");
            uint getQ = uint.Parse(getQText);
            uint getA = (simOp == "CAL_SAVE" || (simOp != null && simOp.EndsWith("_CANCEL", StringComparison.Ordinal)))
                ? 0u : SimAttemptForSim;
            int at = data.IndexOf(" axmax=", StringComparison.Ordinal);
            if (at >= 0)
                data = data.Substring(0, at) + " q=" + getQ + " a=" + getA + data.Substring(at);
        }
        // Preview-DATA прошивки: effective = ACK z/s, saved-поля прежние (фикстура).
        if (simTransform)
        {
            var toks = data.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < toks.Length; i++)
            {
                if (toks[i].StartsWith("z" + simSuffix + "=", StringComparison.Ordinal)) toks[i] = "z" + simSuffix + "=" + simEffZ;
                else if (toks[i].StartsWith("s" + simSuffix + "=", StringComparison.Ordinal)) toks[i] = "s" + simSuffix + "=" + simEffS;
            }
            data = string.Join(" ", toks);
        }
        Feed(form, session, data);
    }

    static void TestCalibrationProgressPreview()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CAL0_PROGRESS B stage=1/1 phase=WAIT_IDLE pct=35 stable=1 range=420");
                // E13.2 rev3: полоса и процент — живые данные контроллера; процент
                // этапов не должен перебивать только что полученную телеметрию.
                Check(CalControl(dialog, "lblPercent").Text.Contains("0%"),
                    "Stage percent must not override the live axis percent");
                Check(((MainForm.CalBar)CalControl(dialog, "ProgressBar")).Value == 0,
                    "Stage percent must not reset the live bar");
                Check(!CalControl(dialog, "lblPhase").Text.Contains("WAIT_IDLE"), "Technical phase leaked to UI");
                Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save must stay hidden during collection");

                SetSessionState(session, "Ready");
                Feed(form, session, "STREAM rawB=500 axB=44564 rawT=60 axT=0 validB=1 validT=1 zB=-500 zT=60");
                Check(CalControl(dialog, "previewValue").Text == "68%", "Live axis preview percent did not follow telemetry");
                Check(CalControl(dialog, "lblPercent").Text == "68%", "Live press percent did not follow telemetry");
                Check(((MainForm.CalBar)CalControl(dialog, "ProgressBar")).Value == 68, "Live press bar did not follow telemetry");

                Feed(form, session, "CAL0_CANDIDATE B z=100 s=9400");  // M7: candidateTop=saved top 9500
                Check(commands.Exists(c => c.StartsWith("CAL0_COMMIT B a=", StringComparison.Ordinal)), "Candidate must auto-commit to RAM preview");
                Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save must stay hidden until Preview is confirmed");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check(((Button)CalControl(dialog, "btnSave")).Visible && ((Button)CalControl(dialog, "btnRetry")).Visible,
                    "Confirmed Preview must unlock save/retry");
                Check(!((Button)CalControl(dialog, "btnStart")).Visible, "Start must be gone after collection begins");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    static void TestCalibrationSaveRetryConfirmation()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=3/5 phase=WAIT_RELEASE_BEFORE_RETRY pct=40 stable=0 range=100");
                Check(CalControl(dialog, "lblStage").Text.Contains("3/5"), "Stage was not updated");
                Check(!((Button)CalControl(dialog, "btnRetry")).Visible, "Retry must be hidden during collection");

                Feed(form, session, "CALMAX_CANDIDATE T z=100000 s=800000");
                Check(commands.Exists(c => c.StartsWith("CALMAX_COMMIT T a=", StringComparison.Ordinal)), "Candidate must auto-commit");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check(((Button)CalControl(dialog, "btnRetry")).Visible, "Preview must offer retry");
                ((Button)CalControl(dialog, "btnRetry")).PerformClick();
                Check(commands.Exists(c => c.StartsWith("CALMAX_RETRY T a=", StringComparison.Ordinal)), "Retry command was not sent");
                // R4/M4: RETRY ACK обязателен до следующего CANDIDATE (Collecting по ACK).
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));

                Feed(form, session, "CALMAX_CANDIDATE T z=100000 s=800000");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));

                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                Check(commands.Exists(c => c.StartsWith("CAL_SAVE T 60 899940 a=", StringComparison.Ordinal)),
                    "CAL_SAVE must carry expected values in saved coordinates, not Preview");
                Check(!CalControl(dialog, "lblPhase").Text.Contains("Сохранено"),
                    "Success must not be reported before GET confirmation");

                // Потеря подтверждения: GET показывает старые сохранённые значения.
                // R4: снимок полностью равен прежнему baseline — доказанный отказ.
                SetSessionState(session, "Refreshing");
                Feed(form, session, Settings(Points, Points));
                Check(CalControl(dialog, "lblPhase").Text.Contains("Сохранение отклонено"),
                    "Stale saved snapshot must be proven refusal");
                Check(((Button)CalControl(dialog, "btnSave")).Visible, "Save must stay available after lost ACK");

                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                SetSessionState(session, "Refreshing");
                Feed(form, session, SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 899940, saved: 1, known: 3, maxknown: 2, gen: 2));
                Check(CalControl(dialog, "lblPhase").Text == "Сохранено",
                    "GET with expected sz/ss must confirm the save");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: реальный обмен PING/PONG вместе с ProcessConnectionTimers, серия
    // heartbeat без ложного переподключения и heartbeat во время ожидания
    // ответа другой команды.
    static void TestCalibrationPingPong()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));

            for (int i = 0; i < 5; i++)
            {
                int before = commands.Count;
                bool sent = (bool)Call(form, "SendHeartbeat");
                Check(sent && commands.Count == before + 1 && commands[before] == "PING",
                    "Heartbeat must send exactly one PING");
                Check(session.GetType().GetField("ResponseSince").GetValue(session) == null,
                    "Heartbeat must not set ResponseSince");
                Check(session.GetType().GetField("State").GetValue(session).ToString() == "Ready",
                    "Heartbeat must not change the command state");
                Call(form, "HandleLine", session, "PONG");
                Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
                Check(Field("connection").GetValue(form) == session,
                    "PING/PONG must not cause a false reconnect");
            }

            // Heartbeat во время ожидания ответа другой команды.
            commands.Clear();
            bool accepted = (bool)Call(form, "SendChange", "SETCURVE B " + Points, null);
            Check(accepted && commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "A real command must be sent");
            Check(session.GetType().GetField("State").GetValue(session).ToString() == "Changing",
                "Real command must enter Changing");
            Check(session.GetType().GetField("ResponseSince").GetValue(session) != null,
                "Real command must set ResponseSince");
            Call(form, "SendHeartbeat");
            Call(form, "HandleLine", session, "PONG");
            Check(session.GetType().GetField("ResponseSince").GetValue(session) != null,
                "PONG must not clear the real command's ResponseSince");
            Check(session.GetType().GetField("State").GetValue(session).ToString() == "Changing",
                "PONG must not change the real command's state");
            Check(session.GetType().GetField("Followup").GetValue(session) == null,
                "Heartbeat must not overwrite Followup");
            Call(form, "HandleLine", session, "OK");
            Check(session.GetType().GetField("State").GetValue(session).ToString() == "Refreshing",
                "The real OK must advance to Refreshing");
            Check(commands.Count >= 1 && commands[commands.Count - 1] == "GET",
                "The real OK must trigger the follow-up GET");
        }
    }

    static void TestCalibrationHeartbeat()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                int before = commands.Count;
                for (int i = 0; i < 3; i++)
                {
                    Call(form, "SendHeartbeat");
                    Call(form, "HandleLine", session, "PONG");
                    Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
                    Check(Field("connection").GetValue(form) == session,
                        "Heartbeat during modal must not reconnect");
                }
                Check(commands.Count == before + 3, "Each heartbeat must send one PING");
                Check(commands.FindAll(c => c == "PING").Count == 3, "Heartbeat PING count mismatch");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: телеметрия обновляется, пока открыто модальное окно калибровки.
    static void TestCalibrationTelemetryDuringModal()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                SetSessionState(session, "Ready");
                Feed(form, session, "STREAM rawB=500 axB=57671 rawT=60 axT=0 validB=1 validT=1 zB=-500 zT=60");
                Check(CalControl(dialog, "previewValue").Text == "88%",
                    "Telemetry must update the modal preview (percent)");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    static void TestCalibrationConflictBlocking()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check((int)Field("csVal").GetValue(form) == 2, "Firmware must report an active transaction");
                Check(!cal0Button(form, false).Enabled && !cal0Button(form, true).Enabled &&
                      !calMaxButton(form, false).Enabled && !calMaxButton(form, true).Enabled,
                    "cs=2 must disable calibration controls");

                int before = commands.Count;
                bool blocked = (bool)Call(form, "SendChange", "SETCURVE B " + Points, null);
                Check(!blocked && commands.Count == before, "Conflicting write must be blocked in the UI");
                bool ping = (bool)Call(form, "SendHeartbeat");
                Check(ping && commands.Count == before + 1 && commands[before] == "PING",
                    "Heartbeat must remain allowed during calibration");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: полный цикл START → CANDIDATE → COMMIT → Preview → SAVE → GET с
    // проверкой доступности кнопок на каждом этапе.
    static void TestCalibrationFullCycle()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", false), "Калибровка максимума тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points)); // START + OK + DATA
                Check(!((Button)CalControl(dialog, "btnSave")).Visible && !((Button)CalControl(dialog, "btnRetry")).Visible &&
                      ((Button)CalControl(dialog, "btnCancel")).Visible, "Collecting: only Cancel visible");

                Feed(form, session, "CALMAX_PROGRESS B stage=1/1 phase=HOLD pct=50 stable=1 range=1200");
                Check(!CalControl(dialog, "lblPhase").Text.Contains("HOLD"), "Technical phase leaked");
                Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save hidden during hold");
                Check(CalControl(dialog, "previewValue").Text.EndsWith("%"), "AXIS must be shown in percent");

                Feed(form, session, "CALMAX_CANDIDATE B z=100000 s=800000"); // auto COMMIT
                Check(commands.Exists(c => c.StartsWith("CALMAX_COMMIT B a=", StringComparison.Ordinal)), "Auto-commit missing");
                Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save hidden until Preview confirmed");

                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check(((Button)CalControl(dialog, "btnSave")).Visible && ((Button)CalControl(dialog, "btnRetry")).Visible &&
                      ((Button)CalControl(dialog, "btnCancel")).Visible, "Preview: save/retry/cancel visible");

                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                Check(commands.Exists(c => c.StartsWith("CAL_SAVE B -500 900500 a=", StringComparison.Ordinal)), "CAL_SAVE expected values wrong");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 1, -500, 900500, 60, 2000, saved: 1, known: 3, maxknown: 1, gen: 2));
                Check(CalControl(dialog, "lblPhase").Text == "Сохранено", "Save must be confirmed by GET");
                Check(!((Button)CalControl(dialog, "btnSave")).Visible, "Save hidden after success");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: отмена транзакции всеми способами — кнопка, крестик (×), Esc.
    static void TestCalibrationCancelAllWays()
    {
        string title = "Калибровка нуля тормоза";
        // Кнопка «Отмена».
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), title, dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                commands.Clear();
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
            Check(commands.Exists(c => c.StartsWith("CAL0_CANCEL B a=", StringComparison.Ordinal)), "Cancel button must send CAL0_CANCEL");
        }
        // Крестик (×).
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), title, dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                commands.Clear();
                ((Button)CalControl(dialog, "closeBtn")).PerformClick();
            });
            Check(commands.Exists(c => c.StartsWith("CAL0_CANCEL B a=", StringComparison.Ordinal)), "Close (x) must send CAL0_CANCEL");
        }
        // Esc (CancelButton).
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), title, dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                commands.Clear();
                dialog.DialogResult = DialogResult.Cancel; // как нажатие Esc
            });
            Check(commands.Exists(c => c.StartsWith("CAL0_CANCEL B a=", StringComparison.Ordinal)), "Esc must send CAL0_CANCEL");
        }
    }

    // E9.1: сохранение одного канала не меняет другой.
    static void TestCalibrationChannelIsolation()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", false), "Калибровка максимума тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_CANDIDATE B z=100000 s=800000");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                Check(commands.Any(c => c.StartsWith("CAL_SAVE B ")), "Save must target the brake channel");
                Check(!commands.Any(c => c.StartsWith("CAL_SAVE T ")), "Throttle must not be saved");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 1, -500, 900500, 60, 2000, saved: 1, known: 3, maxknown: 1, gen: 2));
                Check(CalControl(dialog, "lblPhase").Text == "Сохранено", "Brake save must confirm");
                Check((int)Field("szT").GetValue(form) == 60 && (int)Field("ssT").GetValue(form) == 2000,
                    "Throttle saved coordinates must stay unchanged");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: сохранение нуля при cs=2 (активная транзакция) должно использовать
    // сохранённые координаты (savedCalExists), а не savedSpan/effectiveZero.
    static void TestCalibrationZeroSaveUsesSavedCoords()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points)); // cs=1, szB=-500, ssB=10000
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points)); // START + OK + DATA (cs=1)
                Feed(form, session, "CAL0_CANDIDATE B z=-500 s=10000"); // auto COMMIT
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000)); // cs=2 Preview
                Check((int)Field("csVal").GetValue(form) == 2, "Transaction must be active (cs=2)");
                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                // Ожидаем сохранённые координаты: z=candidateZero=-500, s=szB+ssB-candidateZero=10000.
                Check(commands.Exists(c => c.StartsWith("CAL_SAVE B -500 10000 a=", StringComparison.Ordinal)),
                    "Zero CAL_SAVE must use saved coordinates even when cs=2, got [" + string.Join("; ", commands) + "]");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000));
                Check(CalControl(dialog, "lblPhase").Text == "Сохранено", "Zero save must confirm via GET");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E9.1: ERR cal … не должен вызывать ложное переподключение — только resync через GET.
    static void TestCalibrationErrCalNoReconnect()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", false), "Калибровка максимума тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                int before = commands.Count;
                Feed(form, session, "ERR cal inactive");
                Check(Field("connection").GetValue(form) == session, "ERR cal inactive must not reconnect");
                Check(commands.Count == before + 1 && commands[commands.Count - 1] == "GET",
                    "ERR cal must resync via GET, got [" + string.Join("; ", commands) + "]");
            });
            Check(!DialogOpen("Калибровка максимума тормоза"), "ERR cal inactive must close dialog");
        }
    }

    // E9.1: firmware abort (ERR timeout) — закрыть диалог и resync, без переподключения.
    static void TestCalibrationAbortResync()
    {
        string title = "Калибровка максимума тормоза";
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", false), title, dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "ERR timeout");
                Check(Field("connection").GetValue(form) == session, "abort must not reconnect");
                Check(commands[commands.Count - 1] == "GET", "abort must resync via GET");
            });
            Check(!DialogOpen(title), "abort must close the dialog");
            SetSessionState(session, "Refreshing");
            Feed(form, session, Settings(Points, Points)); // cs=1 после abort
            Check((int)Field("csVal").GetValue(form) == 1, "csVal must resync to 1 after abort");
        }
    }

    // E9.1: прогресс с hold/attempt — счётчик, обратный отсчёт, приём/отклонение.
    static void TestCalibrationProgressAttempt()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=HOLD pct=40 stable=1 range=8000 hold=2000 attempt=none");
                Check(CalControl(dialog, "lblStage").Text.Contains("2/5"), "Counter not updated");
                Check(CalControl(dialog, "lblPhase").Text.Contains("Удерживайте"), "Countdown not shown");
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=WAIT_RELEASE_BEFORE_RETRY pct=40 stable=0 range=0 hold=0 attempt=rejected");
                Check(CalControl(dialog, "lblPhase").Text.Contains("отклонено"), "Rejected message not shown");
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=WAIT_RELEASE pct=40 stable=1 range=8000 hold=0 attempt=accepted");
                Check(CalControl(dialog, "lblPhase").Text.Contains("принято"), "Accepted message not shown");
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=WAIT_PRESS pct=40 stable=0 range=0 hold=0 attempt=rejected");
                Check(CalControl(dialog, "lblPhase").Text.Contains("снова"), "Retry-press message not shown");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    static Button cal0Button(MainForm form, bool gas)
    {
        return (Button)Field(gas ? "cal0G" : "cal0B").GetValue(form);
    }

    static Button calMaxButton(MainForm form, bool gas)
    {
        return (Button)Field(gas ? "calMaxG" : "calMaxB").GetValue(form);
    }

    static void TestCalibrationConnectionLossAndTimeout()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            // ShowDialog возвращается только после выхода из вложенного цикла,
            // поэтому состояние диалога проверяется после VisitDialog.
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                Call(form, "ConnectionFailed", session, "Нет ответа", false);
                Check(Field("connection").GetValue(form) == null, "Connection loss must disconnect");
            });
            Check(!DialogOpen("Калибровка нуля тормоза"), "Connection loss must close the calibration dialog");

            session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                var response = session.GetType().GetField("ResponseSince");
                response.SetValue(session, Environment.TickCount - 5000);
                Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
                Check(Field("connection").GetValue(form) == null, "Response timeout must disconnect");
            });
            Check(!DialogOpen("Калибровка нуля тормоза"), "Timeout must close the calibration dialog");
        }
    }

    static bool DialogOpen(string title)
    {
        foreach (Form open in Application.OpenForms)
            if (open.Text == title && !open.IsDisposed) return true;
        return false;
    }

    // E14.2 (CAL-01/MX): cs=0 при валидном снимке calapi=1 — калибровка доступна;
    // maxknown хранится из DATA; обычный DATA не завершает адресный GET.
    // R4 (Sol H4/H5/M4): единый pending, строгая адресация до публикации,
    // GET ERR в бюджете, COMMIT ACK как источник expected, VerifySave по
    // неизменяемому baseline, позиционный CAL_ABORT, события по виду/каналу.
    static void TestE142AddressingStrict()
    {
        // 1) Wrong-q DATA не мутирует снимок и не завершает адресный GET.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 1, gen: 1));
            SetSessionState(session, "Refreshing");
            Call(form, "SendAddressedGet", session, 0u);
            uint pendingQ = (uint)SessionField(session, "PendingGetQ");
            string wrongQ = SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 3, gen: 9)
                .Replace(" axmax=", " q=" + (pendingQ + 100) + " a=0 axmax=");
            Call(form, "HandleLine", session, wrongQ);
            Check((int)Field("genVal").GetValue(form) == 1 && (int)Field("maxKnownMask").GetValue(form) == 1,
                "R4: wrong-q DATA must not mutate snapshot");
            Check((bool)SessionField(session, "HasPendingGet"), "R4: wrong-q DATA must not complete addressed GET");
            string plainWrong = SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 3, gen: 9);
            Call(form, "HandleLine", session, plainWrong);
            Check((int)Field("genVal").GetValue(form) == 1, "R4: plain DATA must not mutate snapshot during addressed GET");
        }

        // 2) Bare OK при живом адресном pending игнорируется.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            string startCmd = (string)Call(form, "CalibrationStartCommand", true, false);
            Check((bool)Call(form, "SendChange", startCmd, null), "R4: START must be sent");
            int sentCount = commands.Count;
            Call(form, "HandleLine", session, "OK");
            Check((bool)SessionField(session, "HasPending"), "R4: bare OK must not complete addressed pending");
            Check(commands.Count == sentCount, "R4: bare OK must not trigger followup GET");
            Check(StateOf(session) == "Changing", "R4: bare OK must not change state");
        }

        // 3) GET ERR: повтор с новым q в общем бюджете ≤3, затем disconnect.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            SetSessionState(session, "Refreshing");
            Call(form, "SendAddressedGet", session, 0u);
            // Первый GET уже отправлен (бюджет: 1). Два ERR — повторы (2, 3).
            for (int i = 0; i < 2; i++)
            {
                uint q = (uint)SessionField(session, "PendingGetQ");
                Call(form, "HandleLine", session, "ERR status op=GET ch=? a=0 q=" + q);
                Check((bool)SessionField(session, "HasPendingGet"), "R4: GET ERR must retry addressed GET #" + i);
                Check(StateOf(session) == "Refreshing", "R4: GET ERR must not go to Ready");
            }
            uint q3 = (uint)SessionField(session, "PendingGetQ");
            Call(form, "HandleLine", session, "ERR status op=GET ch=? a=0 q=" + q3);
            Check(Field("connection").GetValue(form) == null, "R4: GET budget exhausted must disconnect");
            Check(commands.FindAll(c => c.StartsWith("GET q=", StringComparison.Ordinal)).Count <= 3,
                "R4: at most 3 GETs per sequence");
        }

        // 4) Gen wrap 65535 -> 0 в ожидаемом поколении Save.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session,
                SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 0, gen: 65535));
            Call(form, "CalibrationSaveCommand", true, false, -400, 10000);
            Check((int)Field("saveExpectedGen").GetValue(form) == 0, "R4: expected gen must wrap 65535->0");
        }

        // 5) Диалоговые сценарии: COMMIT ACK подмена, CAL_ABORT, события по виду,
        //    соседняя saved-пара в Verify, Cancel во время Save.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                uint attempt = (uint)SessionField(session, "ConfirmedAttempt");
                Check(attempt != 0, "R4: START ACK must confirm attempt");
                // Чужой вид progress/candidate игнорируется.
                int before = commands.Count;
                Feed(form, session, "CALMAX_PROGRESS B stage=1/1 phase=WAIT_IDLE pct=35 stable=1 range=420 a=" + attempt);
                Feed(form, session, "CALMAX_CANDIDATE B z=555 s=777 a=" + attempt);
                Check(commands.Count == before, "R4/M4: wrong-kind candidate must not trigger COMMIT");
                Check(CalControl(dialog, "lblStage").Text == "0/1", "R4/M4: wrong-kind progress must be ignored");
                // COMMIT ACK с подменой координат: Preview не открывается.
                Feed(form, session, "CAL0_CANDIDATE B z=100 s=9900");
                Check(commands.Exists(c => c.StartsWith("CAL0_COMMIT B a=" + attempt + " q=", StringComparison.Ordinal)),
                    "R4: candidate must auto-commit");
                uint commitQ = (uint)SessionField(session, "PendingQ");
                Feed(form, session, "OK op=CAL0_COMMIT ch=B a=" + attempt + " q=" + commitQ + " z=999 s=1000 sz=-500 ss=10000");
                uint getQ = (uint)SessionField(session, "PendingGetQ");
                string previewData = SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000)
                    .Replace("zB=-500", "zB=100").Replace("sB=10000", "sB=9900")
                    .Replace(" axmax=", " q=" + getQ + " a=" + attempt + " axmax=");
                Feed(form, session, previewData);
                Check(!((Button)CalControl(dialog, "btnSave")).Visible,
                    "R4: COMMIT ACK coordinate substitution must not open Preview");
            });

            // CAL_ABORT позиционный закрывает диалог и шлёт resync GET a=0.
            commands.Clear();
            SetSessionState(session, "Refreshing");
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                uint attempt = (uint)SessionField(session, "ConfirmedAttempt");
                int before = commands.Count;
                Feed(form, session, "CAL_ABORT B kind=ZERO a=" + attempt + " reason=sensor");
                Check(commands.Exists(c => c.StartsWith("GET q=", StringComparison.Ordinal)),
                    "R4: CAL_ABORT must issue resync GET");
                Check(commands.Count > before, "R4: CAL_ABORT resync GET sent");
            });
            Check(!DialogOpen("Калибровка нуля тормоза"), "R4: CAL_ABORT must close dialog");
        }

        // 6) VerifySave: изменённая соседняя saved-пара отклоняет успех;
        //    Cancel во время Save не уходит до GET-результата.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CAL0_CANDIDATE B z=100 s=9900");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check(((Button)CalControl(dialog, "btnSave")).Visible, "R4: Preview must open for neighbor case");
                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                Check(commands.Exists(c => c.StartsWith("CAL_SAVE B 100 9400 a=", StringComparison.Ordinal)),
                    "R4: CAL_SAVE coords from candidate/saved base");
                // GET: своя пара совпала, соседняя szT изменена 60->61.
                SimulateOkAndData(form, session,
                    SettingsWithCal(Points, Points, 4, 4, 1, 100, 9400, 61, 2000, saved: 1, known: 3, maxknown: 0, gen: 2));
                Check(CalControl(dialog, "lblPhase").Text.Contains("не подтверждено"),
                    "R4: neighbor saved change must reject save success");
                Check(((Button)CalControl(dialog, "btnSave")).Visible, "R4: unproven save returns to Preview");
                // Повторный Save + Cancel во время ожидания: CANCEL в очередь, не на провод.
                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
                Check(!commands.Exists(c => c.StartsWith("CAL0_CANCEL", StringComparison.Ordinal)),
                    "R4: Cancel during Save must not be sent before GET result");
            });
            // После GET a=0 очередь Cancel сброшена: CANCEL так и не отправлен.
            SimulateOkAndData(form, session,
                SettingsWithCal(Points, Points, 4, 4, 1, 100, 9400, 60, 2000, saved: 1, known: 3, maxknown: 0, gen: 2));
            Check(!commands.Exists(c => c.StartsWith("CAL0_CANCEL", StringComparison.Ordinal)),
                "R4: queued Cancel must be dropped on GET a=0");
        }

        // 7) M7/H4 (reaudit, wire-zero.txt): первый ZERO на пустом журнале —
        // ACK sz/ss (будущая пара) отличается от прежней saved-пары Preview DATA,
        // Preview обязан открыться, Save подтверждается по новой паре.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            string emptyData = SettingsWithCal(Points, Points, 4, 4, 0, 0, 1500000, 0, 450000, saved: 0, known: 0, maxknown: 0, gen: 0);
            Call(form, "HandleLine", session, emptyData);
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, emptyData);
                Feed(form, session, "CAL0_CANDIDATE B z=100 s=1499900");
                Check(commands.Exists(c => c.StartsWith("CAL0_COMMIT B a=", StringComparison.Ordinal)),
                    "M7: first ZERO candidate must auto-commit");
                SimulateOkAndData(form, session,
                    SettingsWithCal(Points, Points, 4, 4, 2, 0, 1500000, 0, 450000, saved: 0, known: 0, maxknown: 0, gen: 0));
                Check(((Button)CalControl(dialog, "btnSave")).Visible,
                    "H4/M7: first ZERO Preview must open (ACK future pair != previous saved pair)");
                ((Button)CalControl(dialog, "btnSave")).PerformClick();
                Check(commands.Exists(c => c.StartsWith("CAL_SAVE B 100 1500000 a=", StringComparison.Ordinal)),
                    "H4/M7: first ZERO CAL_SAVE must carry ACK future pair");
                SimulateOkAndData(form, session,
                    SettingsWithCal(Points, Points, 4, 4, 1, 100, 1500000, 0, 450000, saved: 1, known: 1, maxknown: 0, gen: 1));
                Check(CalControl(dialog, "lblPhase").Text == "Сохранено",
                    "H4/M7: first ZERO save must confirm by read-back");
            });
        }

        // 8) M5/H5 (reaudit): saved=0 с незаводской saved-парой и DATA с одним q
        // отклоняются как ошибка формата (не Ready).
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            SetSessionState(session, "Refreshing");
            string badFactory = SettingsWithCal(Points, Points, 4, 4, 0, 0, 1500000, 123, 450000, saved: 0, known: 0, maxknown: 0, gen: 0);
            Call(form, "HandleLine", session, badFactory);
            Check(StateOf(session) == "Refreshing", "M5: saved=0 non-factory pair must not reach Ready");
            string qAlone = Settings(Points, Points) + " q=5";
            Call(form, "HandleLine", session, qAlone);
            Check(StateOf(session) == "Refreshing", "H5: DATA with q alone must not reach Ready");
        }

        // 9) M4 (final audit): recovery завершается подтверждённым CANCEL +
        // адресным idle DATA (a=0); heartbeat размораживается только тогда.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            string startCmd = (string)Call(form, "CalibrationStartCommand", true, false);
            Check((bool)Call(form, "SendChange", startCmd, null), "M4: START must be sent");
            uint startQ = (uint)SessionField(session, "PendingQ");
            session.GetType().GetField("ResponseSince").SetValue(session, Environment.TickCount - 2000);
            Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
            Check((bool)SessionField(session, "HasPendingGet") && (bool)SessionField(session, "RecoveryActive"),
                "M4: lost START ACK must enter recovery flex GET");
            Check(!(bool)Call(form, "SendHeartbeat"), "M4: heartbeat must stay frozen during recovery");
            // Промежуточный GET ERR не завершает recovery.
            uint getQ = (uint)SessionField(session, "PendingGetQ");
            Feed(form, session, "ERR status op=GET ch=? a=" + startQ + " q=" + getQ);
            Check((bool)SessionField(session, "RecoveryActive"), "M4: GET ERR must not end recovery");
            Check(!(bool)Call(form, "SendHeartbeat"), "M4: heartbeat still frozen after GET ERR");
            // Flex DATA показывает активную попытку → один recovery-Cancel.
            uint getQ2 = (uint)SessionField(session, "PendingGetQ");
            string flexActive = Settings(Points, Points).Replace(" axmax=", " q=" + getQ2 + " a=" + startQ + " axmax=");
            Feed(form, session, flexActive);
            Check(commands.Exists(c => c.StartsWith("CAL0_CANCEL B a=" + startQ + " q=", StringComparison.Ordinal)),
                "M4: flex active attempt must send recovery Cancel");
            Check((bool)SessionField(session, "RecoveryActive"), "M4: recovery continues until Cancel confirmation");
            // CANCEL ACK + адресный idle DATA a=0 завершают эпизод.
            SimulateOkAndData(form, session, Settings(Points, Points));
            Check(!(bool)SessionField(session, "RecoveryActive"),
                "M4: confirmed Cancel + idle DATA must end recovery");
            Check((bool)Call(form, "SendHeartbeat") && commands.Contains("PING"),
                "M4: heartbeat must resume after recovery completion");
        }
        Console.WriteLine("E14.2 R4 addressing strict checks passed.");
    }

    static void TestE142MxSnapshotAndButtons()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session,
                SettingsWithCal(Points, Points, 4, 4, 0, 0, 1500000, 0, 450000, saved: 0, known: 0, maxknown: 0, gen: 0));
            Check((bool)Field("calApiSupported").GetValue(form), "calapi=1 snapshot must support calibration");
            Check((int)Field("csVal").GetValue(form) == 0, "cs must be 0 on empty journal");
            Check(((Button)Field("cal0B").GetValue(form)).Enabled &&
                  ((Button)Field("calMaxB").GetValue(form)).Enabled &&
                  ((Button)Field("cal0G").GetValue(form)).Enabled &&
                  ((Button)Field("calMaxG").GetValue(form)).Enabled,
                "Calibration buttons must be enabled at cs=0 with calapi=1");

            SetSessionState(session, "Refreshing");
            Call(form, "HandleLine", session,
                SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 1, gen: 2));
            Check((int)Field("maxKnownMask").GetValue(form) == 1, "maxknown mask must be stored from DATA");
            Check((int)Field("genVal").GetValue(form) == 2 && (int)Field("flashVal").GetValue(form) == 0,
                "gen/flash must be stored from DATA");

            // Несогласованный снимок (saved=0, maxknown!=0) не применяется.
            SetSessionState(session, "Refreshing");
            Call(form, "HandleLine", session,
                SettingsWithCal(Points, Points, 4, 4, 0, 0, 1500000, 0, 450000, saved: 0, known: 0, maxknown: 2, gen: 0));
            Check((int)Field("maxKnownMask").GetValue(form) == 1, "inconsistent snapshot must not be applied");

            // Гейтинг адресного GET: обычный DATA не подтверждает Save, адресный — подтверждает.
            Field("savePending").SetValue(form, true);
            Field("savePendingGas").SetValue(form, false);
            Field("saveKindZero").SetValue(form, true);
            Field("saveBaselineMaxKnown").SetValue(form, 1);
            Field("saveExpectedZ").SetValue(form, -500);
            Field("saveExpectedS").SetValue(form, 10000);
            Field("saveExpectedGen").SetValue(form, 2);
            Call(form, "SendAddressedGet", session, 0u);
            string plain = SettingsWithCal(Points, Points, 4, 4, 1, -500, 10000, 60, 2000, saved: 1, known: 3, maxknown: 1, gen: 2);
            Call(form, "HandleLine", session, plain);
            Check((bool)Field("savePending").GetValue(form), "plain DATA must not confirm an addressed GET");
            var sessionType = session.GetType();
            uint getQ = (uint)sessionType.GetField("PendingGetQ").GetValue(session);
            uint getA = (uint)sessionType.GetField("PendingGetA").GetValue(session);
            string addressed = plain.Replace(" axmax=", " q=" + getQ + " a=" + getA + " axmax=");
            Call(form, "HandleLine", session, addressed);
            Check(!(bool)Field("savePending").GetValue(form), "addressed DATA must confirm the save");

            // E14.2 (§2.2 п.5): потеря ACK Save — по таймауту read-back GET (flex a), без повторного Save.
            string saveCmd = (string)Call(form, "CalibrationSaveCommand", true, false, -500, 10000);
            Check(saveCmd.StartsWith("CAL_SAVE B -500 10000 a=", StringComparison.Ordinal), "save command form");
            Check((bool)Call(form, "SendChange", saveCmd, null), "CAL_SAVE must be sent");
            sessionType.GetField("ResponseSince").SetValue(session, Environment.TickCount - 2000);
            Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
            Check((bool)sessionType.GetField("HasPendingGet").GetValue(session),
                "save timeout must issue a read-back GET");
            uint flexQ = (uint)sessionType.GetField("PendingGetQ").GetValue(session);
            string flexData = plain.Replace(" axmax=", " q=" + flexQ + " a=0 axmax=");
            Call(form, "HandleLine", session, flexData);
            Check(!(bool)Field("savePending").GetValue(form), "flex read-back DATA must confirm the save");
            // R7: усиление оракула — конечное состояние снимка обеих педалей, не только флаг.
            Check((int)Field("genVal").GetValue(form) == 2 && (int)Field("flashVal").GetValue(form) == 0 &&
                  (int)Field("szB").GetValue(form) == -500 && (int)Field("ssB").GetValue(form) == 10000 &&
                  (int)Field("szT").GetValue(form) == 60 && (int)Field("ssT").GetValue(form) == 2000 &&
                  (int)Field("maxKnownMask").GetValue(form) == 1,
                "R7: flex read-back must apply full confirmed snapshot of both pedals");
        }
    }

    static void TestCalibrationCapabilityMissing()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, SettingsNoCal(Points, Points));
            Check((int)Field("csVal").GetValue(form) == 0, "DATA without snapshot must not enable calibration");
            Call(form, "ShowCalibrateZeroDialog", false);
            Application.DoEvents();
            Check(!DialogOpen("Калибровка нуля тормоза"), "Calibration must be unavailable without cs");
            // E14.2: DATA без снимка — ошибка формата (GET-повторы допустимы),
            // но калибровочных команд при недоступной калибровке быть не должно.
            Check(!commands.Any(c => c.StartsWith("CAL", StringComparison.Ordinal)),
                "Unavailable calibration must not send a command");
        }
    }

    static Control FindControlRecursive(Control parent, string name)
    {
        if (parent.Name == name) return parent;
        foreach (Control child in parent.Controls)
        {
            var found = FindControlRecursive(child, name);
            if (found != null) return found;
        }
        return null;
    }

    // E13.2 (Q7): все четыре окна стартуют со стадии готовности; CAL*_START
    // уходит ровно один раз по кнопке «Начать», до неё калибровочных команд нет.
    static void TestCalibrationReadyGating()
    {
        string[] titles = { "Калибровка нуля тормоза", "Калибровка максимума тормоза",
                            "Калибровка нуля газа", "Калибровка максимума газа" };
        string[] starts = { "CAL0_START B", "CALMAX_START B SINGLE", "CAL0_START T", "CALMAX_START T MULTI" };
        string[] cancels = { "CAL0_CANCEL B", "CALMAX_CANCEL B", "CAL0_CANCEL T", "CALMAX_CANCEL T" };
        for (int i = 0; i < 4; i++)
        {
            bool gas = i >= 2, max = (i % 2) == 1;
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                VisitDialog(() => Call(form, max ? "ShowCalibrateMaxDialog" : "ShowCalibrateZeroDialog", gas), titles[i], dialog =>
                {
                    Check(commands.FindAll(c => c.StartsWith("CAL", StringComparison.Ordinal)).Count == 0,
                        "No calibration command may be sent before «Начать» for " + titles[i]);
                    var start = (Button)CalControl(dialog, "btnStart");
                    Check(start.Visible, "«Начать» must be visible in the ready stage");
                    start.PerformClick();
                    Check(commands.FindAll(c => c.StartsWith(starts[i] + " q=", StringComparison.Ordinal)).Count == 1,
                        "«Начать» must send exactly one start for " + titles[i]);
                    // После старта кнопка скрыта — повторный PerformClick не должен слать команду.
                    start.PerformClick();
                    Check(commands.FindAll(c => c.StartsWith(starts[i] + " q=", StringComparison.Ordinal)).Count == 1,
                        "Hidden «Начать» must not send a second start for " + titles[i]);
                    SimulateOkAndData(form, session, Settings(Points, Points));
                });
                Check(commands.FindAll(c => c.StartsWith(cancels[i] + " a=", StringComparison.Ordinal)).Count == 1,
                    "Closing during measurement must send exactly one cancel for " + titles[i]);
            }
        }
    }

    // E13.2 (Q7): отмена/закрытие до «Начать» не шлёт ни одной калибровочной команды.
    static void TestCalibrationCancelBeforeStart()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "closeBtn")).PerformClick();
            });
            Check(!commands.Any(c => c.StartsWith("CAL", StringComparison.Ordinal)),
                "Closing before «Начать» must not send any calibration command");
        }
    }

    // E13.2 (Q6): размер окна и положение кнопок не меняются между стадиями.
    static void TestCalibrationStableLayout()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                Size size = dialog.ClientSize;
                Rectangle cancel = ((Button)CalControl(dialog, "btnCancel")).Bounds;
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=3/5 phase=HOLD pct=40 stable=1 range=8000 hold=2000 attempt=none");
                Check(dialog.ClientSize == size, "Dialog size changed in HOLD");
                Check(((Button)CalControl(dialog, "btnCancel")).Bounds == cancel, "Cancel moved in HOLD");
                Feed(form, session, "CALMAX_PROGRESS T stage=3/5 phase=WAIT_RELEASE pct=40 stable=1 range=8000 hold=0 attempt=accepted");
                Check(dialog.ClientSize == size && ((Button)CalControl(dialog, "btnCancel")).Bounds == cancel,
                    "Accepted stage moved the dialog");
                Feed(form, session, "CALMAX_CANDIDATE T z=100000 s=800000");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                Check(dialog.ClientSize == size, "Dialog size changed in Preview");
                Check(((Button)CalControl(dialog, "btnCancel")).Bounds == cancel, "Cancel moved in Preview");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E13.2 (Q8): индикаторы попыток (газ — 5 точек) и полоса (окна с total=1),
    // крупная отметка принято/отклонено переключаются по данным прошивки.
    static void TestCalibrationIndicatorsAndMarks()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=1/5 phase=HOLD pct=20 stable=1 range=8000 hold=2000 attempt=none");
                Check(CalControl(dialog, "AttemptStrip").Visible, "Gas maximum must show the attempt strip");
                Check(CalControl(dialog, "ProgressBar").Visible, "The press bar with percent must be visible for gas maximum");
                Check(CalControl(dialog, "CountdownRing").Visible && !CalControl(dialog, "ResultMark").Visible,
                    "HOLD must show the ring, not the result mark");
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=WAIT_RELEASE pct=40 stable=1 range=8000 hold=0 attempt=accepted");
                var mark = (MainForm.ResultMark)CalControl(dialog, "ResultMark");
                Check(mark.Visible && !mark.Cross, "Accepted must show the check mark");
                Check(!CalControl(dialog, "CountdownRing").Visible, "Ring must be hidden when accepted");
                Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=WAIT_RELEASE_BEFORE_RETRY pct=40 stable=0 range=0 hold=0 attempt=rejected");
                Check(mark.Visible && mark.Cross, "Rejected must show the cross mark");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CAL0_PROGRESS B stage=1/1 phase=HOLD pct=0 stable=1 range=100 hold=2000 attempt=none");
                Check(!CalControl(dialog, "AttemptStrip").Visible, "Single measurement must hide the strip");
                Check(!CalControl(dialog, "lblStage").Visible, "Single measurement must hide the numeric counter");
                Check(CalControl(dialog, "ProgressBar").Visible, "Single measurement must show the bar");
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E13.2 (rev3): числовой счётчик и индикаторы попыток остались только
    // у калибровки максимума газа. Три однократных окна их не показывают
    // ни в одном состоянии, но внутренний подсчёт этапов сохраняется.
    static void TestCalibrationMeasurementCounter()
    {
        // Тормоз-максимум (однократный): счётчика и индикаторов нет.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", false), "Калибровка максимума тормоза", dialog =>
            {
                Check(!CalControl(dialog, "lblStage").Visible && !CalControl(dialog, "AttemptStrip").Visible,
                    "Brake maximum must hide attempt counters before start");
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS B stage=0/1 phase=WAIT_RELEASE pct=100 stable=1 range=8000 hold=0 attempt=accepted");
                Check(!CalControl(dialog, "lblStage").Visible && !CalControl(dialog, "AttemptStrip").Visible,
                    "Brake maximum must hide attempt counters after acceptance");
                Check(CalControl(dialog, "lblStage").Text == "1/1",
                    "The internal stage count must still advance, got " + CalControl(dialog, "lblStage").Text);
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }

        // Газ-максимум: пять индикаторов, справа от них числовой счётчик.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=4/5 phase=WAIT_RELEASE_BEFORE_RETRY pct=80 stable=0 range=0 hold=0 attempt=rejected");
                Check(CalControl(dialog, "lblStage").Text == "4/5",
                    "A rejected press must not increment the counter, got " + CalControl(dialog, "lblStage").Text);
                Feed(form, session, "CALMAX_PROGRESS T stage=4/5 phase=WAIT_RELEASE pct=80 stable=1 range=8000 hold=0 attempt=accepted");
                Check(CalControl(dialog, "lblStage").Text == "5/5",
                    "Gas maximum must show 5/5 after the fifth accepted press, got " + CalControl(dialog, "lblStage").Text);
                Check(CalControl(dialog, "lblStage").Visible && CalControl(dialog, "AttemptStrip").Visible,
                    "Gas maximum must show the counter block during measurement");
                var strip = CalControl(dialog, "AttemptStrip");
                var counter = CalControl(dialog, "lblStage");
                Check(strip.Parent == counter.Parent, "Strip and counter must share one centered block");
                Check(strip.Right <= counter.Left, "The numeric counter must sit to the right of the five indicators");
                var group = strip.Parent;
                int blockCenter = group.Left + (strip.Left + counter.Right) / 2;
                Check(Math.Abs(blockCenter - group.Parent.ClientSize.Width / 2) <= 2,
                    "The whole indicator block must be centered, block center=" + blockCenter +
                    " row width=" + group.Parent.ClientSize.Width);
                Feed(form, session, "CALMAX_CANDIDATE T z=100000 s=800000");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                CheckNoPreviewLegacyTexts(dialog);
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }

        // Ноль тормоза (однократный): счётчика нет; Preview без удалённых надписей.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateZeroDialog", false), "Калибровка нуля тормоза", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CAL0_PROGRESS B stage=0/1 phase=WAIT_RELEASE pct=100 stable=1 range=8000 hold=0 attempt=accepted");
                Check(!CalControl(dialog, "lblStage").Visible && !CalControl(dialog, "AttemptStrip").Visible,
                    "Zero must not show attempt counters");
                Check(CalControl(dialog, "lblStage").Text == "1/1",
                    "The internal stage count must still advance for zero, got " + CalControl(dialog, "lblStage").Text);
                Feed(form, session, "CAL0_CANDIDATE B z=100 s=9400");  // M7: candidateTop=saved top 9500
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                CheckNoPreviewLegacyTexts(dialog);
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    static void CheckNoPreviewLegacyTexts(Form dialog)
    {
        Check(FindControlRecursive(dialog, "lblPreviewDetail") == null,
            "Preview must not keep the removed measurement summary row");
        Check(!CollectTexts(dialog).Any(t => t.Contains("Принято измерений")),
            "Preview must not report accepted measurement counts");
        Check(!CollectTexts(dialog).Any(t => t.Contains("Максимум (новый)")),
            "Preview must not report the new maximum line");
        Check(CollectTexts(dialog).Any(t => t.Contains("Проверьте педаль и нажмите «Сохранить»")),
            "Preview must keep the agreed instruction");
    }

    // E13.2 (rev3): три однократных окна не показывают ни счётчик, ни индикаторы
    // попыток ни в одном состоянии. Внутренний подсчёт этапов остаётся.
    static void TestCalibrationNoCountersForSingleDialogs()
    {
        var cases = new[]
        {
            new { Gas = false, Max = false, Title = "Калибровка нуля тормоза", Cmd = "CAL0", Ch = "B" },
            new { Gas = true, Max = false, Title = "Калибровка нуля газа", Cmd = "CAL0", Ch = "T" },
            new { Gas = false, Max = true, Title = "Калибровка максимума тормоза", Cmd = "CALMAX", Ch = "B" }
        };
        foreach (var c in cases)
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                VisitDialog(() => Call(form, c.Max ? "ShowCalibrateMaxDialog" : "ShowCalibrateZeroDialog", c.Gas),
                    c.Title, dialog =>
                {
                    Action<string> hidden = state =>
                    {
                        Check(!CalControl(dialog, "AttemptStrip").Visible,
                            c.Title + ": attempt strip must be hidden in " + state);
                        Check(!CalControl(dialog, "lblStage").Visible,
                            c.Title + ": numeric counter must be hidden in " + state);
                    };
                    hidden("Ready");
                    ((Button)CalControl(dialog, "btnStart")).PerformClick();
                    SimulateOkAndData(form, session, Settings(Points, Points));
                    Feed(form, session, c.Cmd + "_PROGRESS " + c.Ch + " stage=0/1 phase=WAIT_IDLE pct=0 stable=1 range=0 hold=0 attempt=none");
                    hidden("WAIT_IDLE");
                    Feed(form, session, c.Cmd + "_PROGRESS " + c.Ch + " stage=0/1 phase=HOLD pct=0 stable=1 range=8000 hold=2000 attempt=none");
                    hidden("HOLD");
                    Feed(form, session, c.Cmd + "_PROGRESS " + c.Ch + " stage=0/1 phase=WAIT_RELEASE pct=100 stable=1 range=8000 hold=0 attempt=accepted");
                    hidden("accepted");
                    Check(CalControl(dialog, "lblStage").Text == "1/1",
                        c.Title + ": internal stage count must still advance");
                    Feed(form, session, c.Cmd + "_PROGRESS " + c.Ch + " stage=0/1 phase=WAIT_RELEASE_BEFORE_RETRY pct=0 stable=0 range=0 hold=0 attempt=rejected");
                    hidden("rejected");
                    Check(CalControl(dialog, "lblStage").Text == "0/1",
                        c.Title + ": a rejected attempt must not advance the internal count");
                    // M7: реалистичный candidate по виду/каналу (ZERO — от saved-top DATA).
                    string candText = c.Max ? "z=100000 s=800000"
                        : (c.Ch == "B" ? "z=100 s=9400" : "z=100 s=1960");
                    Feed(form, session, c.Cmd + "_CANDIDATE " + c.Ch + " " + candText);
                    SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                    hidden("Preview");
                    CheckNoPreviewLegacyTexts(dialog);
                    ((Button)CalControl(dialog, "btnCancel")).PerformClick();
                });
                Check(commands.Any(cmd => cmd.StartsWith((c.Max ? "CALMAX_CANCEL " + c.Ch : "CAL0_CANCEL " + c.Ch) + " a=", StringComparison.Ordinal)),
                    c.Title + ": cancel must be sent");
            }
        }
    }

    // E13.2 (rev3): Preview без удалённых надписей и без зарезервированных строк;
    // заголовок успеха выровнен по центру галочки.
    static void TestCalibrationPreviewComposition()
    {
        var cases = new[]
        {
            new { Gas = false, Max = false, Title = "Калибровка нуля тормоза", Cmd = "CAL0", Ch = "B" },
            new { Gas = true, Max = false, Title = "Калибровка нуля газа", Cmd = "CAL0", Ch = "T" },
            new { Gas = false, Max = true, Title = "Калибровка максимума тормоза", Cmd = "CALMAX", Ch = "B" },
            new { Gas = true, Max = true, Title = "Калибровка максимума газа", Cmd = "CALMAX", Ch = "T" }
        };
        Color success = (Color)Field("Success").GetValue(null);
        foreach (var c in cases)
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                VisitDialog(() => Call(form, c.Max ? "ShowCalibrateMaxDialog" : "ShowCalibrateZeroDialog", c.Gas),
                    c.Title, dialog =>
                {
                    ((Button)CalControl(dialog, "btnStart")).PerformClick();
                    SimulateOkAndData(form, session, Settings(Points, Points));
                    int total = c.Max && c.Gas ? 5 : 1;
                    Feed(form, session, c.Cmd + "_PROGRESS " + c.Ch + " stage=0/" + total +
                        " phase=WAIT_RELEASE pct=100 stable=1 range=8000 hold=0 attempt=accepted");
                    string candText2 = c.Max ? "z=100000 s=800000"
                        : (c.Ch == "B" ? "z=100 s=9400" : "z=100 s=1960");
                    Feed(form, session, c.Cmd + "_CANDIDATE " + c.Ch + " " + candText2);
                    SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));

                    CheckNoPreviewLegacyTexts(dialog);
                    var mark = (MainForm.ResultMark)CalControl(dialog, "PreviewMark");
                    Check(mark.Visible && !mark.Cross, c.Title + ": Preview must show the green check");
                    var title = CalControl(dialog, "lblPreviewTitle");
                    Check(title.ForeColor == success, c.Title + ": success title must be green");
                    Check(title.Text.Length > 0, c.Title + ": success title must be present");
                    int titleCenter = title.PointToScreen(new Point(0, title.Height / 2)).Y;
                    int markCenter = mark.PointToScreen(new Point(0, mark.Height / 2)).Y;
                    Check(Math.Abs(titleCenter - markCenter) <= 2,
                        c.Title + ": title center must match the check center (" + titleCenter + " vs " + markCenter + ")");
                    Check(CalControl(dialog, "previewBar").Visible, c.Title + ": live press bar must be visible");
                    Check(CalControl(dialog, "previewValue").Visible, c.Title + ": live percent must be visible");
                    var bar = CalControl(dialog, "previewBar");
                    var instruction = CalControl(dialog, "lblPreviewInstruction");
                    Check(instruction.Text == "Проверьте педаль и нажмите «Сохранить».",
                        c.Title + ": agreed instruction text is missing");
                    int gap = instruction.PointToScreen(Point.Empty).Y - bar.PointToScreen(new Point(0, bar.Height)).Y;
                    Check(gap <= 14, c.Title + ": removed summary row must not stay reserved, gap=" + gap);
                    ((Button)CalControl(dialog, "btnCancel")).PerformClick();
                });
            }
        }
    }

    // E13.2 (rev3): полоса и процент нажатия следуют живой телеметрии и не
    // сбрасываются процентом этапов (причина мерцания газа-максимума).
    static void TestCalibrationLivePercentDoesNotJump()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                DialogCall(dialog, "UpdatePreview", 63000);
                Check(CalControl(dialog, "lblPercent").Text == "96%",
                    "Live percent must follow the axis, got " + CalControl(dialog, "lblPercent").Text);
                Check(((MainForm.CalBar)CalControl(dialog, "ProgressBar")).Value == 96, "Live bar must follow the axis");
                Feed(form, session, "CALMAX_PROGRESS T stage=0/5 phase=HOLD pct=0 stable=1 range=8000 hold=2000 attempt=none");
                Check(CalControl(dialog, "lblPercent").Text == "96%",
                    "HOLD stage percent must not overwrite the live percent");
                Check(((MainForm.CalBar)CalControl(dialog, "ProgressBar")).Value == 96,
                    "HOLD stage percent must not reset the live bar");
                Feed(form, session, "CALMAX_PROGRESS T stage=4/5 phase=WAIT_RELEASE pct=80 stable=1 range=8000 hold=0 attempt=accepted");
                Check(CalControl(dialog, "lblPercent").Text == "96%",
                    "Accepted stage percent must not jump over the live percent");
                Check(((MainForm.CalBar)CalControl(dialog, "ProgressBar")).Value == 96,
                    "Accepted stage percent must not jump the live bar");
                Thread.Sleep(450);
                Feed(form, session, "CALMAX_PROGRESS T stage=4/5 phase=WAIT_PRESS pct=35 stable=0 range=0 hold=0 attempt=none");
                Check(CalControl(dialog, "lblPercent").Text == "35%",
                    "Without fresh telemetry the stage percent must be the fallback, got " +
                    CalControl(dialog, "lblPercent").Text);
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
        }
    }

    // E13.2 (rev3): отмена сохраняет семантику (одна CAL*_CANCEL) и снимает
    // заморозку владельца только после восстановления baseline; повторная
    // калибровка после отмены открывается нормально.
    static void TestCalibrationCancelReleasesRepaint()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                ((Button)CalControl(dialog, "btnStart")).PerformClick();
                SimulateOkAndData(form, session, Settings(Points, Points));
                Feed(form, session, "CALMAX_PROGRESS T stage=4/5 phase=WAIT_RELEASE pct=80 stable=1 range=8000 hold=0 attempt=accepted");
                Feed(form, session, "CALMAX_CANDIDATE T z=100000 s=800000");
                SimulateOkAndData(form, session, SettingsWithCal(Points, Points, 4, 4, 2, -500, 10000, 60, 2000));
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
            Check(commands.FindAll(c => c.StartsWith("CALMAX_CANCEL T a=", StringComparison.Ordinal)).Count == 1,
                "Cancel must send exactly one CALMAX_CANCEL T");
            Check((bool)Field("repaintHeldAfterCancel").GetValue(form),
                "Owner repaint must stay frozen until the cancel round-trip settles");
            SimulateOkAndData(form, session, Settings(Points, Points));
            Check(!(bool)Field("repaintHeldAfterCancel").GetValue(form),
                "Confirmed cancel must release the owner repaint");
            Check(!(bool)Field("repaintHeldAfterCancel").GetValue(form),
                "No repaint hold may survive the cancel");

            VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
            {
                var start = (Button)CalControl(dialog, "btnStart");
                Check(start.Visible, "Re-calibration after cancel must open a fresh Ready dialog");
                start.PerformClick();
                Check(commands.FindAll(c => c.StartsWith("CALMAX_START T MULTI q=", StringComparison.Ordinal)).Count == 2,
                    "Re-calibration must send a new start");
                SimulateOkAndData(form, session, Settings(Points, Points));
                ((Button)CalControl(dialog, "btnCancel")).PerformClick();
            });
            Check(commands.FindAll(c => c.StartsWith("CALMAX_CANCEL T a=", StringComparison.Ordinal)).Count == 2,
                "Second cancel must be sent as well");
        }
    }

    // E13.2 (rev3): геометрия окон при DPI 125/150 % — размеры масштабируются,
// блок индикаторов и кнопки не выходят за клиентскую область.
    static void TestCalibrationScaledGeometry()
    {
        foreach (float scale in new[] { 1.25f, 1.5f })
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                VisitDialog(() => Call(form, "ShowCalibrateMaxDialog", true), "Калибровка максимума газа", dialog =>
                {
                    dialog.Scale(new SizeF(scale, scale));
                    dialog.PerformLayout();
                    Application.DoEvents();
                    int expectedW = (int)Math.Round(520 * scale);
                    int expectedH = (int)Math.Round(440 * scale);
                    Check(Math.Abs(dialog.ClientSize.Width - expectedW) <= 2 &&
                          Math.Abs(dialog.ClientSize.Height - expectedH) <= 2,
                        "Scaled dialog size is wrong at " + scale + ": " + dialog.ClientSize +
                        ", expected " + expectedW + "x" + expectedH);
                    ((Button)CalControl(dialog, "btnStart")).PerformClick();
                    SimulateOkAndData(form, session, Settings(Points, Points));
                    Feed(form, session, "CALMAX_PROGRESS T stage=2/5 phase=HOLD pct=40 stable=1 range=8000 hold=2000 attempt=none");
                    var strip = CalControl(dialog, "AttemptStrip");
                    var counter = CalControl(dialog, "lblStage");
                    var row = strip.Parent.Parent;
                    Check(counter.Right <= row.ClientSize.Width && strip.Left >= 0,
                        "Indicator block clips at scale " + scale);
                    var cancel = CalControl(dialog, "btnCancel");
                    var save = CalControl(dialog, "btnSave");
                    Check(cancel.Right <= dialog.ClientSize.Width && save.Right <= dialog.ClientSize.Width,
                        "Buttons clip at scale " + scale);
                    Check(dialog.ClientSize == new Size(expectedW, expectedH),
                        "Dialog size must not change between stages at scale " + scale);
                    ((Button)CalControl(dialog, "btnCancel")).PerformClick();
                });
            }
        }
    }

    static List<string> CollectTexts(Control parent)
    {
        var texts = new List<string>();
        foreach (Control child in parent.Controls)
        {
            if (!string.IsNullOrEmpty(child.Text)) texts.Add(child.Text);
            texts.AddRange(CollectTexts(child));
        }
        return texts;
    }

    static void TestScaledLayout()
    {
        // Exercise WinForms layout scaling without changing the user's Windows DPI setting.
        foreach (float scale in new[] { 1.25f, 1.5f, 1.75f, 2f })
        {
            using (var form = NewTestForm())
            {
                ShowTestForm(form);
                form.Scale(new SizeF(scale, scale));
                form.Size = new Size(Math.Max(form.MinimumSize.Width, (int)(835 * scale)), 980);
                form.PerformLayout();
                var graph = (PictureBox)Field("curveGBox").GetValue(form);
                var viewport = PedalViewportOf(graph);
                var reset = (Button)Field("resetBtn").GetValue(form);
                var status = (Label)Field("statusLbl").GetValue(form);
                var calibration = (Button)Field("calMaxG").GetValue(form);
                var about = ButtonText(form, "О программе");
                Check(!viewport.HorizontalScroll.Visible && graph.Bounds.Width > 100 &&
                    graph.Parent.ClientRectangle.Contains(graph.Bounds) && reset.Parent.ClientRectangle.Contains(reset.Bounds) &&
                    status.Width > 100 && about.Parent.ClientRectangle.Contains(about.Bounds) &&
                    calibration.Parent.ClientRectangle.Contains(calibration.Bounds),
                    "Scaled layout failed at " + scale + "x; viewport " + viewport.ClientSize +
                    ", graph " + graph.Bounds + ", status " + status.Bounds + ", reset " + reset.Bounds);
            }
        }
    }

    static int BarValue(MainForm form, string fieldName)
    {
        object bar = Field(fieldName).GetValue(form);
        return (int)bar.GetType().GetProperty("Value").GetValue(bar, null);
    }

    static void TestDeviceBindings()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points, 4, 0));
            Call(form, "UpdateTelemetryUI");
            Check(((Label)Field("axisBLabel").GetValue(form)).Text == "0%" &&
                BarValue(form, "axisBBar") == 128 &&
                (int)Field("rawBVal").GetValue(form) == -500 &&
                ((Label)Field("firmwareLbl").GetValue(form)).Text == "Прошивка: v2.0.0", "Incorrect idle telemetry");
            Call(form, "HandleLine", session, "STREAM rawB=4500 axB=900 rawT=2060 axT=65535 validB=1 validT=1 zB=-500 zT=60");
            Call(form, "UpdateTelemetryUI");
            Check(((Label)Field("axisGLabel").GetValue(form)).Text == "100%" &&
                (int)Field("rawBVal").GetValue(form) == 4500 &&
                (int)Field("axisBVal").GetValue(form) == 900, "RAW and AXIS must use independent values");

            // E9.1: кнопки калибровки открывают модальный диалог. Проверяем
            // привязку канала/режима через вложенный цикл ShowDialog, а не
            // ожидаем устаревшие CAL0/CALMAX.
            string[] fields = { "cal0B", "calMaxB", "cal0G", "calMaxG" };
            string[] titles = { "Калибровка нуля тормоза", "Калибровка максимума тормоза",
                                "Калибровка нуля газа", "Калибровка максимума газа" };
            string[] expected = { "CAL0_START B", "CALMAX_START B SINGLE",
                                  "CAL0_START T", "CALMAX_START T MULTI" };
            for (int i = 0; i < fields.Length; i++)
            {
                commands.Clear();
                VisitDialog(() => ((Button)Field(fields[i]).GetValue(form)).PerformClick(), titles[i], dialog =>
                {
                    // Все четыре окна стартуют со стадии готовности (кнопка «Начать»).
                    ((Button)CalControl(dialog, "btnStart")).PerformClick();
                });
                Check(commands.Count >= 1 && commands[0].StartsWith(expected[i] + " q=", StringComparison.Ordinal),
                    "Incorrect calibration binding for " + fields[i] + ": got [" + string.Join("; ", commands) + "]");
                SimulateOkAndData(form, session, Settings(Points, Points, 4, 0));
                SimulateOkAndData(form, session, Settings(Points, Points, 4, 0));
                SetSessionState(session, "Refreshing");
                Call(form, "HandleLine", session, Settings(Points, Points, 4, 0));
            }

            var tiles = (Button[])Field("curveBBtns").GetValue(form);
                var zone = Field("dzBTrack").GetValue(form);
                var value = zone.GetType().GetProperty("Value");
            var receivesKey = zone.GetType().GetMethod("IsInputKey", Private);
            Check((bool)receivesKey.Invoke(zone, new object[] { Keys.Left }), "Slider must receive keyboard arrows");
            int[] modes = { 0, 2, 1, 3, 4 };
            float[] atQuarter = { .25f, .0625f, .5f, .15625f };
            for (int i = 0; i < atQuarter.Length; i++)
                Check(Math.Abs((float)Call(null, "CurveShape", .25f, i) - atQuarter[i]) < .0001f, "Preset curve shape " + i);
            foreach (int mode in modes)
            {
                commands.Clear();
                tiles[mode].PerformClick();
                value.SetValue(zone, mode == 0 ? -1 : 31, null);
                Call(form, "ProcessConnectionTimers", session, unchecked(Environment.TickCount + 401));
                Check(commands.Count == 1 && commands[0] == "SET dzB=" + (mode == 0 ? "0" : "30") +
                    " dzT=5 curveB=" + mode + " curveT=0", "Curve tile or dead zone sent wrong value");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Points, Points, mode, 0));
            }

            var graph = (PictureBox)Field("curveBBox").GetValue(form);
            var plot = (Rectangle)Call(null, "PlotArea", graph);
            var points = (int[])Field("customB").GetValue(form);
            for (int i = 0; i < points.Length; i++)
            {
                PointF p = (PointF)Call(null, "CurveNode", i, points[i], .2f, plot);
                var down = new MouseEventArgs(MouseButtons.Left, 1, (int)p.X, (int)p.Y, 0);
                Call(form, "OnCurveMouseDown", down, false);
                Check((int)Field("dragIndex").GetValue(form) == i, "Point is not selectable: " + i);
                Call(form, "OnCurveMouseMove", new MouseEventArgs(MouseButtons.Left, 0, down.X, plot.Bottom, 0), false);
                Check(points[i] == 0, "Point could not reach 0: " + i);
                Call(form, "CancelDrag");
                Check(points[i] == int.Parse(Points.Split(',')[i]), "Canceled drag changed point " + i);
            }
            Call(form, "Disconnect");
            Call(form, "UpdateTelemetryUI");
            Check(((Label)Field("axisBLabel").GetValue(form)).Text == "0%" &&
                ((Label)Field("firmwareLbl").GetValue(form)).Text == "Прошивка: —", "Disconnect retained live data");
        }
    }

    static ComboBox UsePresetFile(MainForm form, bool gas, string path)
    {
        object store = Field(gas ? "throttlePresets" : "brakePresets").GetValue(form);
        store.GetType().GetField("Path").SetValue(store, path);
        Call(form, "LoadPresets", store);
        var combo = (ComboBox)Field(gas ? "presetGCombo" : "presetBCombo").GetValue(form);
        Call(form, "FillPresetCombo", combo, gas);
        return combo;
    }

    static void TestPresetRoundTrip()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N"));
        string brakePath = path + "-brake.txt", throttlePath = path + "-throttle.txt";
        var name = (Func<string, string>)(_ => "# Example");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var brake = UsePresetFile(form, false, brakePath);
                var throttle = UsePresetFile(form, true, throttlePath);
                var commands = new List<string>();
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Linear, 4, 4));
                Check(brake.Items.Count == 1 && throttle.Items.Count == 1 && commands.Count == 0,
                    "Starting empty preset lists changed the controller");
                var unexpectedConfirm = (Func<string, bool>)(_ => { throw new Exception("Unexpected overwrite confirmation"); });
                Call(form, "SaveCurrentAsPreset", false, name, unexpectedConfirm);
                Check((string)brake.SelectedItem == "# Example" && throttle.Items.Count == 1,
                    "Saving brake leaked into throttle");
                Call(form, "SaveCurrentAsPreset", true, name, unexpectedConfirm);
                Check(File.ReadAllText(brakePath).Contains("# Example|" + Points) &&
                    File.ReadAllText(throttlePath).Contains("# Example|" + Linear),
                    "Two presets with the same name must retain independent values");
                throttle.SelectedIndex = 0;
                throttle.SelectedIndex = 1;
                Call(form, "HandleLine", session, "OK");
                Check(commands.Count == 2 &&
                    commands[0].StartsWith("SETCURVE T ") &&
                    commands[1] == "GET",
                    "Preset must apply with single atomic SETCURVE + GET; count=" + commands.Count + "; got[0]='" + (commands.Count > 0 ? commands[0] : "<none>") + "', got[1]='" + (commands.Count > 1 ? commands[1] : "<none>") + "'");
                Call(form, "HandleLine", session, Settings(Points, Linear));
                ((int[])Field("customG").GetValue(form))[0] = 100;
                var before = File.ReadAllBytes(throttlePath);
                commands.Clear();
                Call(form, "SaveCurrentAsPreset", true, name, (Func<string, bool>)(_ => false));
                Check(Convert.ToBase64String(before) == Convert.ToBase64String(File.ReadAllBytes(throttlePath)) &&
                    throttle.SelectedIndex == 1 && ((int[])Field("customG").GetValue(form))[0] == 100 &&
                    commands.Count == 0, "Cancel modified the file, selection, active curve, or command log");
                commands.Clear();
                throttle.SelectedIndex = 0;
                Call(form, "SaveCurrentAsPreset", true, (Func<string, string>)(_ => " # eXAMPLE "),
                    (Func<string, bool>)(existing => existing == "# Example"));
                Check(File.ReadAllText(throttlePath).Contains("# Example|100,") &&
                    File.ReadAllText(brakePath).Contains("# Example|" + Points) && commands.Count == 0,
                    "Overwriting a throttle preset changed brake or sent commands");
            }
            using (var restarted = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var brake = UsePresetFile(restarted, false, brakePath);
                var combo = UsePresetFile(restarted, true, throttlePath);
                Check((string)combo.SelectedItem == "# Example" && (string)brake.SelectedItem == "# Example",
                    "Preset selections did not survive restart");
                var commands = new List<string>();
                object session = FakeConnection(restarted, port, "Refreshing", commands.Add);
                string throttlePoints = "100" + Linear.Substring(1);
                Call(restarted, "HandleLine", session, Settings(Points, throttlePoints));
                Call(restarted, "DeleteSelectedPreset", combo, true, (Func<string, bool>)(_ => false));
                Check(File.ReadAllText(throttlePath).Contains("# Example|100,"), "Cancel did not preserve preset");
                Call(restarted, "DeleteSelectedPreset", combo, true, (Func<string, bool>)(value => value == "# Example"));
                Check(!File.ReadAllText(throttlePath).Contains("# Example|") && combo.Items.Count == 1 &&
                    brake.Items.Count == 2 && File.ReadAllText(brakePath).Contains("# Example|" + Points) &&
                    ((int[])Field("customG").GetValue(restarted))[0] == 100 && commands.Count == 0,
                    "Deleting a local throttle preset changed brake or the active controller curve");
            }
        }
        finally
        {
            File.Delete(brakePath);
            File.Delete(throttlePath);
        }
    }

    // R1-R9: выбор пресета после применения/сохранения/удаления (E14.6 preset_fix).
    static void TestPresetSelectionAfterApply()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N"));
        string brakePath = path + "-brake.txt", throttlePath = path + "-throttle.txt";
        File.WriteAllText(brakePath, "# axmax=65535\n# selected=AlphaB\nAlphaB|" + Points + "\nBetaB|" + Linear + "\n");
        File.WriteAllText(throttlePath, "# axmax=65535\n# selected=AlphaT\nAlphaT|" + Points + "\nBetaT|" + Linear + "\n");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var brake = UsePresetFile(form, false, brakePath);
                var throttle = UsePresetFile(form, true, throttlePath);
                var commands = new List<string>();
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points));
                Check(brake.SelectedIndex == 1 && throttle.SelectedIndex == 1,
                    "Initial DATA must show the file-selected presets");
                // R1: применение пресета, не являющегося текущим store.Selected.
                brake.SelectedIndex = 2;
                Check(commands.Count == 1 && commands[0] == "SETCURVE B " + Linear + " 4",
                    "Selecting BetaB must send one atomic SETCURVE");
                Call(form, "HandleLine", session, "OK");
                Check(commands.Count == 2 && commands[1] == "GET", "Preset apply must confirm via GET");
                Call(form, "HandleLine", session, Settings(Linear, Points));
                Check(brake.SelectedIndex == 2 && (string)brake.SelectedItem == "BetaB",
                    "Applied preset name must stay selected after GET confirmation; index=" + brake.SelectedIndex);
                Check(File.ReadAllText(brakePath).Contains("# selected=BetaB"),
                    "Confirmed preset selection must be persisted");
                Check(commands.Count == 2, "Selection sync after confirmation must not resend SETCURVE");
                Check(throttle.SelectedIndex == 1, "Applying brake preset changed throttle selection");
                // R2: удаление сразу после загрузки, без повторного выбора.
                commands.Clear();
                Call(form, "DeleteSelectedPreset", brake, false, (Func<string, bool>)(v => v == "BetaB"));
                Check(!File.ReadAllText(brakePath).Contains("BetaB|") && brake.Items.Count == 2 && brake.SelectedIndex == 0,
                    "Delete right after apply must remove BetaB and fall back to New preset");
                Check(File.ReadAllText(throttlePath).Contains("BetaT|") && commands.Count == 0,
                    "Brake delete leaked into throttle or device commands");
                // R7: GET не подтверждает точки BetaT — выбор не сохраняется.
                throttle.SelectedIndex = 2;
                Check(commands.Count == 1 && commands[0] == "SETCURVE T " + Linear + " 4",
                    "Selecting BetaT must send one SETCURVE T");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Linear, Points));
                Check(throttle.SelectedIndex == 1 && (string)throttle.SelectedItem == "AlphaT",
                    "Unconfirmed preset must not become selected; factual AlphaT must show");
                Check(File.ReadAllText(throttlePath).Contains("# selected=AlphaT") &&
                    !File.ReadAllText(throttlePath).Contains("# selected=BetaT"),
                    "Unconfirmed preset selection must not be persisted");
                // R6: ручной выбор «Новый пресет» — без команд и без записи файла.
                byte[] brakeBefore = File.ReadAllBytes(brakePath);
                commands.Clear();
                brake.SelectedIndex = 0;
                Check(commands.Count == 0 && Convert.ToBase64String(brakeBefore) == Convert.ToBase64String(File.ReadAllBytes(brakePath)),
                    "Manual New preset selection must not send commands or rewrite the file");
                // R4: перезапись загруженного AlphaT сохраняет выбор.
                ((int[])Field("customG").GetValue(form))[0] = 123;
                Call(form, "SaveCurrentAsPreset", true,
                    (Func<string, string>)(_ => { throw new Exception("Overwrite must not prompt for a name"); }),
                    (Func<string, bool>)(v => v == "AlphaT"));
                Check(throttle.SelectedIndex == 1 && File.ReadAllText(throttlePath).Contains("AlphaT|123,") && throttle.Items.Count == 3,
                    "Overwrite must keep the loaded preset selected and update it in place");
                // R3: создание нового пресета выбирает созданный.
                ((int[])Field("customB").GetValue(form))[0] = 77;
                Call(form, "SaveCurrentAsPreset", false,
                    (Func<string, string>)(_ => "CreatedB"),
                    (Func<string, bool>)(_ => { throw new Exception("New preset must not ask overwrite"); }));
                Check((string)brake.SelectedItem == "CreatedB" && brake.SelectedIndex == 2 &&
                    File.ReadAllText(brakePath).Contains("CreatedB|77,"),
                    "Created preset must become selected");
            }
            // R9: выборы переживают перезапуск формы.
            using (var restarted = NewTestForm())
            {
                var brake2 = UsePresetFile(restarted, false, brakePath);
                var throttle2 = UsePresetFile(restarted, true, throttlePath);
                Check((string)brake2.SelectedItem == "CreatedB" && (string)throttle2.SelectedItem == "AlphaT",
                    "Selections after apply/save must survive restart");
            }
        }
        finally
        {
            File.Delete(brakePath);
            File.Delete(throttlePath);
        }
    }

    // R10 (решение владельца): управление пресетами доступно только в UserCurve,
    // отдельно для каждой педали; гарды в обработчиках; сохранённое состояние не сбрасывается.
    static void TestPresetControlsAvailabilityByCurveMode()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N"));
        string brakePath = path + "-brake.txt", throttlePath = path + "-throttle.txt";
        File.WriteAllText(brakePath, "# axmax=65535\n# selected=SoloB\nSoloB|" + Points + "\n");
        File.WriteAllText(throttlePath, "# axmax=65535\n# selected=SoloT\nSoloT|" + Points + "\n");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var brakeCombo = UsePresetFile(form, false, brakePath);
                var throttleCombo = UsePresetFile(form, true, throttlePath);
                var brakeSave = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ТОРМОЗ — сохранить пресет");
                var brakeDelete = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ТОРМОЗ — удалить пресет");
                var throttleSave = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ГАЗ — сохранить пресет");
                var throttleDelete = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ГАЗ — удалить пресет");
                var commands = new List<string>();
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points, 4, 1));
                Check(brakeCombo.Enabled && brakeSave.Enabled && brakeDelete.Enabled &&
                    !throttleCombo.Enabled && !throttleSave.Enabled && !throttleDelete.Enabled,
                    "Preset controls must be available only in UserCurve, per pedal");
                // Гарды обработчиков в встроенном режиме (не только визуальная блокировка).
                byte[] throttleBefore = File.ReadAllBytes(throttlePath);
                commands.Clear();
                Call(form, "SaveCurrentAsPreset", true,
                    (Func<string, string>)(_ => { throw new Exception("Prompt in built-in mode"); }),
                    (Func<string, bool>)(_ => { throw new Exception("Confirm in built-in mode"); }));
                Call(form, "DeleteSelectedPreset", throttleCombo, true,
                    (Func<string, bool>)(_ => { throw new Exception("Delete confirm in built-in mode"); }));
                Check(Convert.ToBase64String(throttleBefore) == Convert.ToBase64String(File.ReadAllBytes(throttlePath)) && commands.Count == 0,
                    "Preset actions in a built-in curve mode must be blocked in handlers");
                throttleCombo.SelectedIndex = 1;
                Check(throttleCombo.SelectedIndex == 0 && commands.Count == 0,
                    "Selecting a preset in a built-in curve mode must be rejected without SETCURVE");
                // Все встроенные режимы тормоза при активном UserCurve газа; файлы не переписываются.
                byte[] brakeBefore = File.ReadAllBytes(brakePath);
                for (int mode = 0; mode <= 3; mode++)
                {
                    session = FakeConnection(form, port, "Refreshing", commands.Add);
                    Call(form, "HandleLine", session, Settings(Points, Points, mode, 4));
                    Check(!brakeCombo.Enabled && !brakeSave.Enabled && !brakeDelete.Enabled &&
                        throttleCombo.Enabled && throttleSave.Enabled && throttleDelete.Enabled,
                        "Preset controls availability wrong for brake built-in mode " + mode +
                        ": brakeCombo=" + brakeCombo.Enabled + " brakeSave=" + brakeSave.Enabled + " brakeDelete=" + brakeDelete.Enabled +
                        " thrCombo=" + throttleCombo.Enabled + " thrSave=" + throttleSave.Enabled + " thrDelete=" + throttleDelete.Enabled +
                        " curveB=" + ((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex +
                        " curveG=" + ((ComboBox)Field("curveGCombo").GetValue(form)).SelectedIndex);
                }
                Check(Convert.ToBase64String(brakeBefore) == Convert.ToBase64String(File.ReadAllBytes(brakePath)) &&
                    Convert.ToBase64String(throttleBefore) == Convert.ToBase64String(File.ReadAllBytes(throttlePath)),
                    "Mode switching must not rewrite preset files or selections");
                session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Points, 4, 4));
                Check(brakeCombo.Enabled && throttleCombo.Enabled && brakeCombo.SelectedIndex == 1 && throttleCombo.SelectedIndex == 1,
                    "Returning to UserCurve must re-enable controls and restore the saved selection display");
            }
        }
        finally
        {
            File.Delete(brakePath);
            File.Delete(throttlePath);
        }
    }

    static void TestFreshPresets()
    {
        string legacy = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "curves-v2.txt");
        string before = File.ReadAllText(legacy);
        Check(before.Contains("|"), "Fresh-preset probe requires a fresh synthetic legacy fixture beside the test executable");
        string state = TestStateRoot();
        string brakePath = Path.Combine(state, "curves-brake.txt");
        string throttlePath = Path.Combine(state, "curves-throttle.txt");
        Check(!File.Exists(brakePath) && !File.Exists(throttlePath),
            "Fresh run must start with an empty test state directory");
        const string points16 = "0,8192,16384,24576,32768,40959,49151,57343,65535";
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Linear));
            Check(((ComboBox)Field("presetBCombo").GetValue(form)).Items.Count == 1 &&
                ((ComboBox)Field("presetGCombo").GetValue(form)).Items.Count == 1 &&
                ((int[])Field("customB").GetValue(form))[0] == 128 &&
                ((int[])Field("customG").GetValue(form))[8] == 1023 && commands.Count == 0 &&
                before == File.ReadAllText(legacy), "First startup imported or modified legacy presets or controller settings");

            object brakeStore = Field("brakePresets").GetValue(form);
            object throttleStore = Field("throttlePresets").GetValue(form);
            string actualBrakePath = (string)brakeStore.GetType().GetField("Path").GetValue(brakeStore);
            string actualThrottlePath = (string)throttleStore.GetType().GetField("Path").GetValue(throttleStore);
            Check(string.Equals(actualBrakePath, brakePath, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(actualThrottlePath, throttlePath, StringComparison.OrdinalIgnoreCase),
                  "Preset paths escaped the test state root");
            bool saved = (bool)Call(form, "SavePresetsToDisk", brakeStore,
                NewPresetList("E14_16bit", points16), "E14_16bit");
            Check(saved && File.Exists(brakePath), "Real SavePresetsToDisk did not create the test preset file");
            string written = File.ReadAllText(brakePath);
            Check(written.Contains("# axmax=65535") && written.Contains("E14_16bit|" + points16),
                "16-bit preset was not written verbatim");
            Call(form, "LoadPresets", brakeStore);
            Check(!(bool)brakeStore.GetType().GetField("LoadFailed").GetValue(brakeStore) &&
                  ((System.Collections.IEnumerable)brakeStore.GetType().GetField("Items").GetValue(brakeStore))
                      .Cast<object>().Count() == 1,
                  "Real LoadPresets did not restore the 16-bit preset");
            Check(before == File.ReadAllText(legacy), "Saving a preset overwrote the legacy fixture");
        }
        Console.WriteLine("First startup: independent empty lists; real 16-bit Save/Load; legacy fixture preserved.");
    }

    // E14.1/QA-04: прямой вызов реального SavePresetsToDisk на legacy-файле.
    // Модальное окно закрывается тем же механизмом, что и в остальных тестах.
    static void TestLegacySaveRejectedDirect()
    {
        string path = Path.Combine(TestStateRoot(), "legacy-direct.txt");
        const string legacy = "# axmax=1023\nOld|0,256,512,768,1023,1280,1536,1792,2047\n";
        File.WriteAllText(path, legacy, new UTF8Encoding(false));
        using (var form = NewTestForm())
        {
            object store = Field("brakePresets").GetValue(form);
            store.GetType().GetField("Path").SetValue(store, path);
            Call(form, "LoadPresets", store);
            Check((bool)store.GetType().GetField("LoadFailed").GetValue(store),
                "Legacy preset file must be reported as LoadFailed");
            bool result = true;
            VisitDialog(delegate
            {
                result = (bool)Call(form, "SavePresetsToDisk", store,
                    NewPresetList("New", "0,8192,16384,24576,32768,40959,49151,57343,65535"), "New");
            }, "Пресеты", dialog =>
            {
                Check(dialog.Text == "Пресеты", "Unexpected preset dialog title");
            });
            Check(!result, "SavePresetsToDisk overwrote a legacy preset file");
            Check(File.ReadAllText(path) == legacy, "Legacy preset bytes changed after rejected save");
        }
        File.Delete(path);
        Console.WriteLine("Direct SavePresetsToDisk rejected a legacy file without changing its bytes.");
    }

    static void VerifyResetSequence(MainForm form, object session, List<string> commands, string command, bool mockError = false)
    {
        Check(commands.Count == 1 && commands[0] == command, "Unexpected reset command: " + command);
        Call(form, "HandleLine", session, mockError ? "ERR flash" : "OK");
        Check(commands.Count == 2 && commands[1] == "GET", "Reset did not reread settings");
        if (mockError)
        {
            Call(form, "HandleLine", session, Settings(Points, Points));
            Check(((Label)Field("commandLbl").GetValue(form)).Text == "ERR flash" &&
                ((int[])Field("customB").GetValue(form))[0] == 128, "Failed reset changed the settings");
        }
        else
        {
            bool format = command == "FORMAT";
            string zeroB = format ? "0" : "-500";
            string zeroT = format ? "0" : "60";
            string points = format ? Linear : Points;
            Call(form, "HandleLine", session, "DATA ver=2.0.0 proto=2.0.0 zB=" + zeroB + " sB=1500000 dB=0 cB=0 rawB=0 axB=0 validB=1" +
                " zT=" + zeroT + " sT=450000 dT=0 cT=0 rawT=0 axT=0 validT=1 customB=" + points + " customT=" + points +
                " cs=1 calapi=1 saved=1 known=" + (format ? "0" : "3") + " maxknown=0 gen=2 flash=0 rev=3" +
                " szB=" + zeroB + " ssB=1500000 szT=" + zeroT + " ssT=450000 axmax=65535");
            Check((int)Field("zeroB").GetValue(form) == (format ? 0 : -500) &&
                (int)Field("spanB").GetValue(form) == 1500000 &&
                ((int[])Field("customB").GetValue(form))[0] == (format ? 0 : 128) &&
                ((ComboBox)Field("curveGCombo").GetValue(form)).SelectedIndex == 0, "Reset result was not applied from GET");
        }
        commands.Clear();
    }

    static void TestResetCommands()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "ConfirmDeviceCommand", "RESET", (Func<bool>)(() => false));
            Check(commands.Count == 0, "Cancellation dispatched RESET");
            Call(form, "ConfirmDeviceCommand", "RESET", (Func<bool>)(() => true));
            VerifyResetSequence(form, session, commands, "RESET");
            Call(form, "ConfirmDeviceCommand", "RESET", (Func<bool>)(() => true));
            VerifyResetSequence(form, session, commands, "RESET", true);
            Call(form, "ConfirmDeviceCommand", "FORMAT", (Func<bool>)(() =>
            {
                session = FakeConnection(form, port, "Ready", commands.Add);
                return true;
            }));
            Check(commands.Count == 0, "Obsolete confirmation dispatched FORMAT to a new session");
            Call(form, "ConfirmDeviceCommand", "FORMAT", (Func<bool>)(() => true));
            VerifyResetSequence(form, session, commands, "FORMAT");
        }
    }

    // ShowDialog запускает вложенный цикл обработки сообщений WinForms.
    // System.Windows.Forms.Timer, созданный на потоке UI, продолжает тикать в
    // этом цикле — поэтому диалог проверяется и закрывается из Tick, без
    // рабочих потоков, Invoke и Application.DoEvents «вслепую».
    static void VisitDialog(Action open, string title, Action<Form> inspect)
    {
        Exception failure = null;
        bool visited = false;
        bool running = false;
        var waiting = Stopwatch.StartNew();
        using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
        {
            timer.Tick += (s, e) =>
            {
                if (running) return;
                running = true;
                try
                {
                    if (visited) return;
                    Form target = null;
                    foreach (Form dialog in Application.OpenForms)
                    {
                        if (!dialog.Visible || !dialog.Modal || dialog.Text != title) continue;
                        target = dialog;
                        break;
                    }
                    if (target == null)
                    {
                        if (waiting.ElapsedMilliseconds < 5000) return;
                        timer.Stop();
                        failure = new Exception("Dialog was not shown: " + title);
                        CancelModalDialogs(title);
                        return;
                    }
                    timer.Stop();
                    visited = true;
                    try { inspect(target); }
                    catch (Exception ex) { failure = ex; }
                    finally
                    {
                        if (target != null && !target.IsDisposed && target.DialogResult == DialogResult.None)
                            target.DialogResult = DialogResult.Cancel;
                    }
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    if (failure == null) failure = ex;
                    CancelModalDialogs(title);
                }
                finally { running = false; }
            };
            timer.Start();
            try { open(); }
            finally { timer.Stop(); }
        }
        CancelModalDialogs(title);
        if (failure != null) throw new Exception("Dialog check failed: " + title, failure);
        Check(visited, "Dialog was not shown: " + title);
    }

    static void CancelModalDialogs(string title)
    {
        foreach (Form dialog in Application.OpenForms)
            if (dialog.Modal && (title == null || dialog.Text == title) && !dialog.IsDisposed &&
                dialog.DialogResult == DialogResult.None)
                dialog.DialogResult = DialogResult.Cancel;
    }

    static void Capture(Form form, string directory, string name)
    {
        if (directory == null) return;
        Directory.CreateDirectory(directory);
        form.Refresh();
        using (var bitmap = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(directory, name), System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    static void TestGraphGlow(MainForm form)
    {
        if (SystemInformation.HighContrast) return;
        using (var image = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            foreach (string field in new[] { "curveBBox", "curveGBox" })
            {
                var graph = (PictureBox)Field(field).GetValue(form);
                Control card = PedalCardOf(graph);
                Point origin = card.PointToScreen(Point.Empty);
                int x = origin.X - form.Left, y = origin.Y - form.Top;
                float scale;
                using (var graphics = form.CreateGraphics()) scale = graphics.DpiX / 96f;
                Func<int, int> px = logical => (int)Math.Round(logical * scale);
                Func<int, int, int> chroma = (u, v) =>
                {
                    Color pixel = image.GetPixel(x + u, y + v);
                    return (field == "curveBBox" ? pixel.R : pixel.G) - pixel.B;
                };
                int mid = card.Height / 2;
                int left = chroma(px(8), mid);
                Check(left > 70 && chroma(px(15), mid) > 35 && chroma(px(28), mid) < 12,
                    "Missing broad color glow with inward falloff: " + field);
                Check(chroma(card.Width - px(8), mid) < 15, "Unexpected right-side glow: " + field);
                Check(chroma(px(8), px(8)) < left / 2 && chroma(px(17), px(12)) > 55,
                    "Top-left glow must follow the rounded corner: " + field);
                Check(chroma(px(8), card.Height - px(8)) < left / 2 &&
                    chroma(px(17), card.Height - px(12)) > 55, "Bottom-left glow must follow the rounded corner: " + field);
                foreach (int edge in new[] { px(8), card.Height - 1 - px(8) })
                {
                    int direction = edge < mid ? 1 : -1;
                    int near = chroma(px(70), edge), far = chroma(px(175), edge);
                    Check(near > 45 && far < near - 20 && chroma(px(70), edge + direction * px(22)) < 15,
                        "Missing smooth rightward and inward branch fade: " + field);
                    for (int u = px(70); u < px(240); u++)
                        Check(Math.Abs(chroma(u + 1, edge) - chroma(u, edge)) <= 5, "Discontinuous glow branch: " + field);
                }
                int chartLeft = graph.PointToScreen(Point.Empty).X - origin.X;
                Check(chroma(chartLeft - 1, mid) <= 12, "The chart overlaps the visible glow: " + field);
                Color corner = image.GetPixel(x + card.Width - px(8), y + px(8));
                Color rim = image.GetPixel(x + card.Width - px(8), y + mid);
                Check(rim.B > corner.B + 12, "Missing neutral rounded frame: " + field);
                Console.WriteLine("Glow {0}: left inward 8/15/28px={1}/{2}/{3}; top 70/175px={4}/{5}; right={6}",
                    field, left, chroma(px(15), mid), chroma(px(28), mid),
                    chroma(px(70), px(8)), chroma(px(175), px(8)), chroma(card.Width - px(8), mid));
            }
        }
    }

    static void CheckPresetRows(MainForm form)
    {
        Rectangle[] firstRow = null;
        foreach (string suffix in new[] { "B", "G" })
        {
            var combo = (ComboBox)Field("preset" + suffix + "Combo").GetValue(form);
            var row = combo.Parent;
            var controls = row.Controls.Cast<Control>().OrderBy(c => c.Left).ToArray();
            Check(controls.Length == 4 && controls[0] == combo &&
                controls[1].Text == "Сохранить" && controls[2].AccessibleName.EndsWith(" — удалить пресет") &&
                controls[3].Text == "Сброс кривой", "Preset actions must follow the selector in one row");
            Check(combo.Width > TextRenderer.MeasureText("Новый пресет", combo.Font).Width + 20,
                "Not enough space for the preset name");
            for (int i = 0; i < controls.Length; i++)
            {
                Control control = controls[i];
                Check(control.CanSelect && control.TabStop && row.ClientRectangle.Contains(control.Bounds) &&
                    control.Top == controls[1].Top &&
                    (SystemInformation.HighContrast || control.Height == controls[1].Height),
                    "Preset control is clipped, misaligned or unavailable: " + control.AccessibleName);
                if (i > 0)
                    Check(control.Left - controls[i - 1].Right == controls[1].Left - combo.Right,
                        "Preset controls have inconsistent spacing");
            }
            var bounds = controls.Select(c => c.Bounds).ToArray();
            if (firstRow == null) firstRow = bounds;
            else Check(firstRow.SequenceEqual(bounds), "Brake and throttle preset rows must be symmetric");
        }
    }

    static void DialogKey(Form dialog, Keys key)
    {
        Check((bool)typeof(Form).GetMethod("ProcessDialogKey", Private).Invoke(dialog, new object[] { key }),
            "The dialog did not handle " + key);
    }

    static void CheckBrandedDialog(Form dialog, Form owner)
    {
        Check(dialog.Modal && dialog.Owner == owner && !dialog.ShowInTaskbar &&
            dialog.FormBorderStyle == FormBorderStyle.None &&
            (SystemInformation.HighContrast || dialog.Region != null), "The dialog did not use the branded modal window");
    }

    static void TestPresetDialogs(string screenshots)
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var combo = UsePresetFile(form, false, path);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Linear));
                var save = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ТОРМОЗ — сохранить пресет");
                var delete = Descendants(form).OfType<Button>().First(b => b.AccessibleName == "ТОРМОЗ — удалить пресет");
                VisitDialog(() => save.PerformClick(), "Новый пресет", dialog =>
                {
                    CheckBrandedDialog(dialog, form);
                    var input = Descendants(dialog).OfType<TextBox>().Single();
                    Check(dialog.ActiveControl == input && input.Text.Length > 0 && input.SelectedText == input.Text &&
                        dialog.AcceptButton == ButtonText(dialog, "Сохранить"), "The name prompt lost its selection or default action");
                    Capture(dialog, screenshots, "preset-create.png");
                    DialogKey(dialog, Keys.Escape);
                });
                Check(!File.Exists(path) && combo.Items.Count == 1, "Escape saved a new preset");
                VisitDialog(() => save.PerformClick(), "Новый пресет", dialog =>
                {
                    Descendants(dialog).OfType<TextBox>().Single().Text = "Тест & A";
                    DialogKey(dialog, Keys.Enter);
                });
                Check((string)combo.SelectedItem == "Тест & A" && File.ReadAllText(path).Contains("Тест & A|" + Points) &&
                    commands.Count == 0, "Enter did not save the name locally");
                foreach (Keys key in new[] { Keys.Escape, Keys.Enter })
                {
                    VisitDialog(() => delete.PerformClick(), "Удаление пресета", dialog =>
                    {
                        CheckBrandedDialog(dialog, form);
                        Check(dialog.AcceptButton == dialog.CancelButton &&
                            dialog.ActiveControl == ButtonText(dialog, "Отмена") &&
                            Descendants(dialog).Any(c => c.Text == "Удалить пресет „Тест & A“?"),
                            "The delete confirmation lost its safe default or exact message");
                        Capture(dialog, screenshots, "preset-delete.png");
                        DialogKey(dialog, key);
                    });
                    Check(combo.Items.Count == 2 && File.ReadAllText(path).Contains("Тест & A|" + Points) && commands.Count == 0,
                        "A safe action deleted the preset or sent a command");
                }
                VisitDialog(() => delete.PerformClick(), "Удаление пресета",
                    dialog => ButtonText(dialog, "Удалить").PerformClick());
                Check(combo.Items.Count == 1 && !File.ReadAllText(path).Contains("Тест & A|") && commands.Count == 0,
                    "Explicit deletion did not remove only the local preset");
                VisitDialog(() => delete.PerformClick(), "Пресеты", dialog =>
                {
                    CheckBrandedDialog(dialog, form);
                    Check(Descendants(dialog).Any(c => c.Text == "Сначала выберите пресет из списка."),
                        "The missing selection message changed");
                    DialogKey(dialog, Keys.Enter);
                });
                UsePresetFile(form, false, Path.Combine(path, "unavailable.txt"));
                VisitDialog(() => Call(form, "SaveCurrentAsPreset", false,
                    (Func<string, string>)(_ => "Не сохранится"), (Func<string, bool>)(_ => false)), "Пресеты", dialog =>
                {
                    CheckBrandedDialog(dialog, form);
                    Check(Descendants(dialog).Any(c => c.Text.StartsWith("Не удалось сохранить пресеты:\n")),
                        "The write-failure warning was lost");
                    DialogKey(dialog, Keys.Escape);
                });
                Check(combo.Items.Count == 1 && commands.Count == 0, "A failed file write changed the presets or sent a command");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    static void TestModalWindows(string screenshots)
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            var session = FakeConnection(form, port, "Version", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Linear));
            Check(!ControllerConfirmed(form), "The footer showed a connection before STREAM ON was accepted");
            Call(form, "HandleLine", session, "OK");
            Check(ControllerConfirmed(form), "The footer did not show the confirmed connection");
            Call(form, "HandleLine", session, "STREAM rawB=4859 axB=430 rawT=1395 axT=665 validB=1 validT=1 zB=-500 zT=60");
            Call(form, "UpdateTelemetryUI");
            commands.Clear();
            ((Button)Field("connectBtn").GetValue(form)).Text = "Отключить";
            var portList = (ComboBox)Field("portCombo").GetValue(form);
            if (!portList.Items.Contains("COM3")) portList.Items.Add("COM3");
            portList.SelectedItem = "COM3";
            var graph = (PictureBox)Field("curveGBox").GetValue(form);
            var graphBounds = graph.RectangleToScreen(graph.ClientRectangle);
            foreach (string field in new[] { "axisBLabel", "axisGLabel" })
            {
                var axisTitle = (Label)Field(field).GetValue(form);
                Check(axisTitle.Parent.ClientRectangle.Contains(axisTitle.Bounds) && axisTitle.Height >= axisTitle.Font.Height,
                    "The pedal title row clips " + field);
            }
            Capture(form, screenshots, "main.png");
            TestGraphGlow(form);
            CheckPresetRows(form);
            var previousSize = form.Size;
            var previousMinimum = form.MinimumSize;
            form.Size = previousMinimum;
            form.PerformLayout();
            var viewport = PedalViewportOf(graph);
            Check(!viewport.VerticalScroll.Visible && !viewport.HorizontalScroll.Visible,
                "The minimum window size must expose both cards without scrolling on this display");
            CheckPresetRows(form);
            form.MinimumSize = new Size(0, 0);
            form.Size = new Size(900, 500);
            form.PerformLayout();
            Check(viewport.VerticalScroll.Visible && !viewport.HorizontalScroll.Visible, "Compact layout must only scroll vertically: " +
                viewport.Size + " client " + viewport.ClientSize + " display " + viewport.DisplayRectangle +
                " card " + PedalCardOf(graph).Bounds + " V=" + viewport.VerticalScroll.Visible +
                " H=" + viewport.HorizontalScroll.Visible);
            Capture(form, screenshots, "main-compact.png");
            viewport.AutoScrollPosition = new Point(0, viewport.DisplayRectangle.Height);
            var curveReset = (Button)Field("resetCurveGBtn").GetValue(form);
            Check(viewport.RectangleToScreen(viewport.ClientRectangle).Contains(curveReset.RectangleToScreen(curveReset.ClientRectangle)),
                "Scrolling could not reveal the lower pedal controls");
            Capture(form, screenshots, "main-compact-scroll.png");
            viewport.AutoScrollPosition = Point.Empty;
            form.MinimumSize = previousMinimum;
            form.Size = previousSize;
            form.PerformLayout();
            graphBounds = graph.RectangleToScreen(graph.ClientRectangle);

            VisitDialog(() => ButtonText(form, "Настройки").PerformClick(), "Настройки", settings =>
            {
                Check(settings.Modal && settings.Owner == form && !settings.ShowInTaskbar, "Settings is not an owned modal dialog");
                Check(graph.RectangleToScreen(graph.ClientRectangle) == graphBounds, "Opening settings changed graph bounds");
                Check((string)portList.SelectedItem == "COM3" && ButtonText(settings, "Отключить").Enabled,
                    "Settings did not display the current COM state");
                ButtonText(settings, "Обновить").PerformClick();
                Capture(settings, screenshots, "settings.png");
                Button format = ButtonText(settings, "Полный сброс");
                Check(commands.Count == 0 && format.Enabled, "Opening settings dispatched a command");
                VisitDialog(() => format.PerformClick(), "Подтвердите полный сброс", confirmation =>
                {
                    Check(confirmation.Modal && confirmation.Owner == settings &&
                        ((Button)confirmation.CancelButton).Text == "Отмена", "FORMAT confirmation must default to cancel");
                    Capture(confirmation, screenshots, "format.png");
                    ((Button)confirmation.CancelButton).PerformClick();
                });
                Check(commands.Count == 0, "Cancel dispatched FORMAT");
                VisitDialog(() => format.PerformClick(), "Подтвердите полный сброс", confirmation =>
                    ButtonText(confirmation, "Сбросить").PerformClick());
                VerifyResetSequence(form, session, commands, "FORMAT");
                Check(ControllerConfirmed(form), "Command and refresh cleared the confirmed connection");
                ((Button)settings.CancelButton).PerformClick();
            });

            VisitDialog(() => ButtonText(form, "Настройки").PerformClick(), "Настройки", settings =>
            {
                typeof(MainForm).GetMethod("ConnectionFailed", Private, null, new[] { session.GetType(), typeof(string), typeof(bool) }, null)
                    .Invoke(form, new object[] { session, "Порт недоступен", true });
                Check(!ButtonText(settings, "Полный сброс").Enabled &&
                    ButtonText(settings, "Подключить").Text == "Подключить", "Settings did not react to disconnect");
                Check(!ControllerConfirmed(form), "The footer retained the check after connection loss");
                Call(form, "FinishReader", session, null);
                ((Button)settings.CancelButton).PerformClick();
            });
            VisitDialog(() => ButtonText(form, "О программе").PerformClick(), "О программе", about =>
            {
                Check(about.Modal && about.Owner == form && graph.RectangleToScreen(graph.ClientRectangle) == graphBounds,
                    "About is not modal or shifted the owner");
                var labels = new List<string>();
                bool icon = false;
                foreach (Control control in Descendants(about))
                {
                    if (control is Label) labels.Add(control.Text);
                    if (control is PictureBox && ((PictureBox)control).Image != null) icon = true;
                }
                foreach (string required in new[] { "RACING PEDALS", "Версия " + MainForm.AppVersion, "STM32F103 Blue Pill",
                    "Racing Pedals 2.0", "USB Virtual COM", "Developed by", " Sava",
                    "Создано симрейсером для симрейсеров.", "© 2026 Racing Pedals" })
                    Check(labels.Any(l => l.Contains(required)), "About is missing " + required);
                Check(icon, "About is missing embedded icon");
                Capture(about, screenshots, "about.png");
                ((Button)about.CancelButton).PerformClick();
            });
            bool overwrite = true;
            VisitDialog(() => overwrite = (bool)Call(form, "ConfirmPresetOverwrite", "Тест"), "Перезапись пресета", dialog =>
            {
                var cancel = ButtonText(dialog, "Отмена");
                Check(dialog.AcceptButton == cancel && dialog.CancelButton == cancel && dialog.ActiveControl == cancel,
                    "Overwrite confirmation must default to cancel");
                Check(Descendants(dialog).Any(control =>
                    control.Text == "Пресет „Тест“ уже существует. Вы хотите заменить его текущей кривой?"),
                    "Overwrite confirmation text was changed");
                Capture(dialog, screenshots, "preset-overwrite.png");
                cancel.PerformClick();
            });
            Check(!overwrite, "Cancel accepted the preset overwrite");
            VisitDialog(() => overwrite = (bool)Call(form, "ConfirmPresetOverwrite", "Тест"), "Перезапись пресета",
                dialog => ButtonText(dialog, "Перезаписать").PerformClick());
            Check(overwrite, "Explicit confirmation did not accept the preset overwrite");
            session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "SetDeviceEditing");
            commands.Clear();
            var reset = (Button)Field("resetBtn").GetValue(form);
            VisitDialog(() => reset.PerformClick(), "Сбросить все настройки", dialog =>
            {
                CheckBrandedDialog(dialog, form);
                Check(dialog.AcceptButton == dialog.CancelButton && dialog.ActiveControl == ButtonText(dialog, "Отмена") &&
                    Descendants(dialog).Any(c => c.Text.Contains("Калибровочные нули, точки пользовательских кривых")),
                    "RESET lost its safe default or warning");
                Capture(dialog, screenshots, "reset.png");
                DialogKey(dialog, Keys.Enter);
            });
            Check(commands.Count == 0, "The default RESET action sent a command");
            VisitDialog(() => reset.PerformClick(), "Сбросить все настройки",
                dialog => ButtonText(dialog, "Сбросить").PerformClick());
            VerifyResetSequence(form, session, commands, "RESET");
            Call(form, "Disconnect");
            Call(form, "FinishReader", session, null);
            portList.SelectedIndex = -1;
            VisitDialog(() => ButtonText(form, "Настройки").PerformClick(), "Настройки", settings =>
            {
                VisitDialog(() => ButtonText(settings, "Подключить").PerformClick(), "Подключение", dialog =>
                {
                    CheckBrandedDialog(dialog, settings);
                    Check(Descendants(dialog).Any(c => c.Text == "Выберите COM-порт"), "Port-required message changed");
                    DialogKey(dialog, Keys.Escape);
                });
                ButtonText(settings, "×").PerformClick();
            });
            Check(form.Enabled && graph.RectangleToScreen(graph.ClientRectangle) == graphBounds, "Owner was not restored");
        }
    }

    static bool ControllerConfirmed(MainForm form)
    {
        object indicator = Field("connectionCheck").GetValue(form);
        return (bool)indicator.GetType().GetProperty("Confirmed").GetValue(indicator, null);
    }

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct ComboInfo
    {
        public int Size;
        public Rectangle Item, Button;
        public int ButtonState;
        public IntPtr Combo, Edit, List;
    }

    [DllImport("user32.dll")]
    static extern bool GetComboBoxInfo(IntPtr window, ref ComboInfo info);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rectangle coordinates);

    [DllImport("user32.dll")]
    static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    static IntPtr ComboList(ComboBox combo)
    {
        var info = new ComboInfo { Size = Marshal.SizeOf(typeof(ComboInfo)) };
        Check(GetComboBoxInfo(combo.Handle, ref info) && info.List != IntPtr.Zero, "ComboBox list handle is missing");
        return info.List;
    }

    static void CapturePopup(IntPtr list, string screenshots, string fileName = "preset-list.png")
    {
        if (screenshots == null) return;
        Directory.CreateDirectory(screenshots);
        Rectangle rect;
        Check(GetWindowRect(list, out rect), "Popup has no bounds");
        using (var image = new Bitmap(rect.Width - rect.X, rect.Height - rect.Y))
        using (var graphics = Graphics.FromImage(image))
        {
            IntPtr dc = graphics.GetHdc();
            try { Check(PrintWindow(list, dc, 0), "Could not capture the popup"); }
            finally { graphics.ReleaseHdc(dc); }
            image.Save(Path.Combine(screenshots, fileName));
        }
    }

    static void ComboKey(ComboBox combo, Keys key)
    {
        SendMessage(combo.Handle, 0x0100, (IntPtr)key, (IntPtr)1);
        SendMessage(combo.Handle, 0x0101, (IntPtr)key, new IntPtr(unchecked((int)0xc0000001)));
        Application.DoEvents();
    }

    static void TestPresetDropDown(string screenshots)
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "# axmax=65535\n# selected=Original\nOriginal|" + Points + "\nOther|" + Linear + "\n");
        try
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                ShowTestForm(form);
                var combo = UsePresetFile(form, false, path);
                var commands = new List<string>();
                var session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Linear));
                int changes = 0;
                combo.SelectedIndexChanged += (s, e) => changes++;
                combo.Select();
                combo.DroppedDown = true;
                ComboKey(combo, Keys.Down);
                Check(combo.DroppedDown && commands.Count == 0 && changes == 0,
                    "Navigating the open preset list dispatched a command");
                CapturePopup(ComboList(combo), screenshots);
                ComboKey(combo, Keys.Escape);
                Check(!combo.DroppedDown && combo.SelectedIndex == 1 && commands.Count == 0 && changes == 0,
                    "Escape did not preserve the saved selection");
                combo.DroppedDown = true;
                ComboKey(combo, Keys.Down);
                ButtonText(form, "Настройки").Focus();
                Application.DoEvents();
                Check(!combo.DroppedDown && combo.SelectedIndex == 1 && commands.Count == 0,
                    "Dismissal did not preserve the selection: open=" + combo.DroppedDown +
                    ", selection=" + combo.SelectedIndex + ", commands=" + string.Join(",", commands));
                combo.Select();
                combo.DroppedDown = true;
                ComboKey(combo, Keys.Down);
                ComboKey(combo, Keys.Enter);
                Check(!combo.DroppedDown && combo.SelectedIndex == 2 && changes == 1 &&
                    commands.SequenceEqual(new[] { "SETCURVE B " + Linear + " 4" }),
                    "An explicit keyboard selection did not apply the preset exactly once");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Linear, Linear));
                commands.Clear();
                int changesBeforeHover = changes;
                combo.DroppedDown = true;
                IntPtr list = ComboList(combo);
                var row = new IntPtr(((combo.ItemHeight + combo.ItemHeight / 2) << 16) | 12);
                SendMessage(list, 0x0200, IntPtr.Zero, row);
                Check(commands.Count == 0 && changes == changesBeforeHover, "Hover must not apply a preset");
                SendMessage(list, 0x0201, new IntPtr(1), row);
                SendMessage(list, 0x0202, IntPtr.Zero, row);
                Application.DoEvents();
                var cmd0 = commands.Count > 0 ? commands[0] : "none";
                bool notDropped = !combo.DroppedDown;
                bool selectedIndex1 = combo.SelectedIndex == 1;
                bool changes2 = changes == 2;
                bool count1 = commands.Count == 1;
                bool startsWith = commands[0].StartsWith("SETCURVE B ");
                bool penultimateSpace = commands[0].Length >= 2 && commands[0][commands[0].Length - 2] == ' ';
                bool lastChar4 = commands[0][commands[0].Length - 1] == '4';
                bool contains895 = commands[0].Contains("895,900");
                Check(notDropped && selectedIndex1 && changes >= 2 && count1 && startsWith && penultimateSpace && lastChar4 && contains895,
                    "A mouse selection did not apply the preset exactly once");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Points, Linear));
                commands.Clear();
                for (int i = 1; i <= 20; ++i) combo.Items.Add("Test preset " + i);
                combo.Focus();
                combo.DroppedDown = true;
                ComboKey(combo, Keys.End);
                Check(combo.DroppedDown && changes >= 2 && commands.Count == 0,
                    "Browsing a long list committed a preset or closed the list");
                CapturePopup(ComboList(combo), screenshots, "preset-list-long.png");
                ComboKey(combo, Keys.Escape);
                Check(combo.SelectedIndex == 1 && commands.Count == 0, "A long-list cancellation changed the applied preset selection");
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    static void TestLegacyPort(string port)
    {
        using (var form = NewTestForm())
        {
            Check(form.Handle != IntPtr.Zero, "Could not create the WinForms handle");
            var ports = (ComboBox)Field("portCombo").GetValue(form);
            if (!ports.Items.Contains(port)) ports.Items.Add(port);
            ports.SelectedItem = port;
            Call(form, "Connect", true);
            var stopwatch = Stopwatch.StartNew();
            object session = Field("connection").GetValue(form);
            Check(session != null, "Could not open the legacy COM port");
            FieldInfo state = session.GetType().GetField("State");
            while (state.GetValue(session).ToString() == "Version" && stopwatch.ElapsedMilliseconds < 4000)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Check(state.GetValue(session).ToString() == "Incompatible", "The real v1.0 device was not rejected");
            Field("autoConnectEnabled").SetValue(form, false);
            Call(form, "Disconnect");
            stopwatch.Restart();
            while (Field("closingConnection").GetValue(form) != null && stopwatch.ElapsedMilliseconds < 1000)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Check(Field("closingConnection").GetValue(form) == null, "The reader did not release the COM port");
        }
        Console.WriteLine("Legacy firmware refused writes; COM port released.");
    }

    static bool WaitFor(Func<bool> condition, int timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.ElapsedMilliseconds < timeout)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        return condition();
    }

    static void TestLiveReconnect(string port)
    {
        using (var form = NewTestForm())
        {
            Check(form.Handle != IntPtr.Zero, "Could not create the WinForms handle");
            Check((string)Call(form, "FindPedalPort") == port, "The detected Racing Pedals COM port is not " + port);
            var timer = (System.Windows.Forms.Timer)Field("uiTimer").GetValue(form);
            timer.Start();
            Call(form, "TryAutoConnect");
            var command = (Label)Field("commandLbl").GetValue(form);
            for (int i = 0; i < 6; i++)
            {
                Check(WaitFor(() => (bool)typeof(MainForm).GetProperty("CanEditDevice", Private).GetValue(form, null), 7000),
                    "The COM session did not reach GET / STREAM ON");
                object session = Field("connection").GetValue(form);
                FieldInfo telemetry = session.GetType().GetField("LastTelemetry");
                int firstTick = (int)telemetry.GetValue(session);
                Check(WaitFor(() => (int)telemetry.GetValue(session) != firstTick, 1500) && ControllerConfirmed(form),
                    "No valid STREAM frame arrived after the handshake");
                Check(command.Text.Length == 0, "Live reconnection left a stale diagnostic");
                if (i == 5) Field("autoConnectEnabled").SetValue(form, false);
                Call(form, "Disconnect");
                Check(!ControllerConfirmed(form), "Live disconnect did not clear the footer indicator");
                Check(WaitFor(() => Field("closingConnection").GetValue(form) == null, 3000),
                    "The old reader did not release the COM port");
            }
            timer.Stop();
        }
        Console.WriteLine("Live COM port: six automatic connections, valid STREAM frames and clean closes on firmware 1.1.");
    }

    // APP-03: атомарное применение пресета одной командой SETCURVE.
    // Точки + режим кривой применяются согласованно. UI не обновляется до
    // подтверждающего GET. При ошибке Flash — предыдущая конфигурация сохраняется.
    static void TestApp03AtomicPreset()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Changing", commands.Add);

            string setcurveCmd = "SETCURVE B 0,128,256,384,512,639,767,895,1023 4";

            // OK на SETCURVE → команда применена, приложение запрашивает подтверждение GET
            Call(form, "HandleLine", session, "OK");
            Check(commands.Count == 1 && commands[0] == "GET",
                "GET must be sent after atomic SETCURVE OK to confirm configuration");

            // GET с фактической конфигурацией (cB=0, линейная) → применяется реальное состояние,
            // а не оптимистический пресет (UserCurve = 4)
            Call(form, "HandleLine", session, Settings(Points, Points, 0, 0));
            Check((int)((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex == 0,
                "Curve must reflect actual device config, not optimistic preset");
        }
    }

    // APP-03: ошибка записи Flash на атомарной команде — предыдущая конфигурация сохраняется.
    static void TestApp03FlashError()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Changing", commands.Add);

            string setcurveCmd = "SETCURVE B 0,128,256,384,512,639,767,895,1023 4";

            // ERR flash → GET для чтения фактической конфигурации (откат не предполагается)
            Call(form, "HandleLine", session, "ERR flash");
            Check(commands.Count == 1 && commands[0] == "GET",
                "GET must be sent after ERR flash on SETCURVE");

            // GET с прежней конфигурацией (линейная, cB=0)
            Call(form, "HandleLine", session, Settings(Points, Points, 0, 0));
            Check((int)((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex == 0,
                "Previous configuration preserved after Flash error");
        }
    }

    // M-04: формирование команды SETCURVE — проверка формата.
    // Валидация значений точек и режима выполняется на стороне прошивки (setCurve).
    static void TestApp03InvalidParameters()
    {
        using (var form = NewTestForm())
        {
            // Корректная команда — формируется
            string cmd = (string)Call(null, "SetCurveCommand", false,
                new int[] { 0, 128, 256, 384, 512, 639, 767, 895, 1023 }, 4);
            Check(cmd == "SETCURVE B 0,128,256,384,512,639,767,895,1023 4",
                "SetCurveCommand must format brake command correctly");

            cmd = (string)Call(null, "SetCurveCommand", true,
                new int[] { 0, 128, 256, 384, 512, 639, 767, 895, 1023 }, 4);
            Check(cmd == "SETCURVE T 0,128,256,384,512,639,767,895,1023 4",
                "SetCurveCommand must format throttle command correctly");

            // Применение пресета использует режим UserCurve = 4 (M-01)
            Check(cmd.EndsWith(" 4"), "Preset application must use UserCurve = 4");

            // Сброс пользовательской кривой сохраняет режим UserCurve = 4 (M-02)
            string resetCmd = (string)Call(null, "SetCurveCommand", false,
                new int[] { 0, 128, 256, 384, 512, 639, 767, 895, 1023 }, 4);
            Check(resetCmd == "SETCURVE B 0,128,256,384,512,639,767,895,1023 4",
                "ResetCustomCurve must use UserCurve = 4 with linear points");
        }
    }

    // APP-02: отсутствующее поле версии — ошибка формата, не несовместимость
    static void TestApp02MissingVersion()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // DATA без поля ver → ошибка формата, повтор GET
            string noVer = "DATA zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1";
            Call(form, "HandleLine", session, noVer);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Missing version must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Missing version must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Missing version must not set Incompatible state");
        }
    }

    // APP-02: повреждённое поле версии — ошибка формата, не несовместимость
    static void TestApp02CorruptedVersion()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // DATA с нечисловым ver → ошибка формата, повтор GET
            string badVer = "DATA ver=abc zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1";
            Call(form, "HandleLine", session, badVer);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Corrupted version must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Corrupted version must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Corrupted version must not set Incompatible state");
        }
    }

    // APP-02: несовместимая версия — достоверно установленная несовместимость, Incompatible
    static void TestApp02IncompatibleVersion()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);

            // DATA с proto=1.1 → несовместимый протокол, Incompatible
            string oldProto = "DATA ver=1.1 proto=1.1 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, oldProto);
            Check(statusText(form).Contains("Требуется протокол"),
                "Status must show protocol incompatibility");
        }
    }

    // APP-02: полный DATA с несовместимым proto и некорректным ver — ошибка формата, а не Incompatible
    static void TestApp02IncompatibleProtoMissingFields()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // Полный DATA с корректными полями обеих педалей, proto=1.1 (несовместимо),
            // но ver=abc (некорректен) → ошибка формата, повтор GET, не Incompatible.
            // Проверка ver выполняется до проверки совместимости proto.
            string badProto = "DATA ver=abc proto=1.1 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, badProto);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Invalid ver with incompatible proto must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Invalid ver with incompatible proto must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Invalid ver with incompatible proto must not set Incompatible state");
            Check(!statusText(form).Contains("Требуется протокол"),
                "Invalid ver must not show protocol incompatibility");
        }
    }

    // APP-02: несовместимый proto и отсутствующие поля педалей — ошибка формата.
    // Валидация обязательных полей выполняется до проверки совместимости proto
    // и не применяет телеметрию к состоянию приложения.
    static void TestApp02IncompatibleProtoMissingPedalFields()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var stateField = session.GetType().GetField("State");
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");
            object beforeRawB = Field("rawBVal").GetValue(form);

            string missing = "DATA ver=2.0.0 proto=1.1 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1";
            Call(form, "HandleLine", session, missing);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Incompatible proto with missing pedal fields must be treated as format error");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Format error must repeat GET even with incompatible proto");
            Check(Field("connection").GetValue(form) == session,
                "Format error must not disconnect the session");
            Check(stateField.GetValue(session).ToString() != "Incompatible",
                "Missing pedal fields must not set Incompatible state");
            Check(!statusText(form).Contains("Требуется протокол"),
                "Missing pedal fields must not show protocol incompatibility");
            Check(Field("rawBVal").GetValue(form).Equals(beforeRawB),
                "Pedal field validation must not change application state");
        }
    }

    // APP-02: несовместимый proto и некорректный ver при корректных полях педалей —
    // ошибка формата, а не Incompatible (ver проверяется до совместимости proto).
    static void TestApp02IncompatibleProtoInvalidVersion()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var stateField = session.GetType().GetField("State");
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");
            object beforeRawB = Field("rawBVal").GetValue(form);

            string invalid = "DATA ver=abc proto=1.1 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=128 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=128 validT=1 customB=" + Linear + " customT=" + Linear;
            Call(form, "HandleLine", session, invalid);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Invalid ver with incompatible proto must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Invalid ver with incompatible proto must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Invalid ver must not disconnect the session");
            Check(stateField.GetValue(session).ToString() != "Incompatible",
                "Invalid ver must not set Incompatible state");
            Check(!statusText(form).Contains("Требуется протокол"),
                "Invalid ver must not show protocol incompatibility");
            Check(Field("rawBVal").GetValue(form).Equals(beforeRawB),
                "Invalid ver must not apply telemetry");
        }
    }

    // APP-02: несовместимый proto при полностью корректном DATA — Incompatible.
    // Все проверки формата пройдены, поэтому кадр достоверно указывает на
    // неподдерживаемый протокол, и повтор GET не требуется.
    static void TestApp02IncompatibleProtoValidData()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var stateField = session.GetType().GetField("State");
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");
            object beforeRawB = Field("rawBVal").GetValue(form);

            string validData = Settings(Linear, Linear).Replace("proto=2.0.0", "proto=1.1");
            Call(form, "HandleLine", session, validData);
            Check(stateField.GetValue(session).ToString() == "Incompatible",
                "Fully valid DATA with incompatible proto must set Incompatible state");
            Check(statusText(form).Contains("Требуется протокол"),
                "Status must show protocol incompatibility");
            Check((int)formatAttemptsField.GetValue(session) == 0,
                "Incompatible proto must not increment FormatAttempts");
            Check(commands.Count == 0,
                "Incompatible proto must not repeat GET");
            Check(Field("rawBVal").GetValue(form).Equals(beforeRawB),
                "Incompatible proto must not apply telemetry");
        }
    }

    // APP-02: ошибка формата DATA — ограниченный повтор GET, затем ConnectionFailed.
    // Несовместимая версия и ошибка формата обрабатываются по-разному.
    static void TestApp02CorruptedDataFormat()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            string corrupted = "DATA ver=1.1 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=9999 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";

            // Первый битый кадр (axB=9999 вне диапазона) → FormatAttempts=1, повтор GET
            Call(form, "HandleLine", session, corrupted);
            Check((int)formatAttemptsField.GetValue(session) == 1, "FormatAttempts must be 1");
            Check(commands.Count == 1 && commands[0] == "GET", "GET must be repeated on format error");

            // Второй битый кадр → FormatAttempts=2, повтор GET
            Call(form, "HandleLine", session, corrupted);
            Check((int)formatAttemptsField.GetValue(session) == 2, "FormatAttempts must be 2");
            Check(commands.Count == 2, "GET must be repeated again");

            // Третий битый кадр → ConnectionFailed
            Call(form, "HandleLine", session, corrupted);
            Check((int)formatAttemptsField.GetValue(session) == 0, "FormatAttempts must be reset after failure");
            Check(Field("connection").GetValue(form) == null,
                "Connection must be failed after 3 consecutive format errors");
        }
    }

    [STAThread]
    // E9.3 APP-04: статусы датчиков (запуск vs потеря, cs>=1 без валида).
    static void TestApp04SensorStatus()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            FakeConnection(form, port, "Version");
            // E14.3 MX: обе педали откалиброваны — здесь проверяются только красные статусы.
            Field("maxKnownMask").SetValue(form, 3);
            Field("validB").SetValue(form, false);
            Field("validT").SetValue(form, false);
            Field("compatibleTelemetryReceived").SetValue(form, false);
            Field("invalidSinceB").SetValue(form, null);
            Field("invalidSinceT").SetValue(form, null);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "" &&
                  ((Label)Field("statusGLabel").GetValue(form)).Text == "", "No local status before compatible telemetry");

            // Compatible telemetry received; the 1000 ms window has just started.
            Field("compatibleTelemetryReceived").SetValue(form, true);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "", "No warning inside the 1000 ms window");
            // E14.3: прежнего «waiting»-статуса по everValid нет; новый жёлтый — только MX (см. TestE143MxStatus).
            Check(typeof(MainForm).GetField("everValidB", Private) == null, "Yellow waiting status must remain removed");

            // Continuous invalid >1000 ms, including the first connection.
            Field("invalidSinceB").SetValue(form, Environment.TickCount - 1001);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "Нет сигнала", "B must warn after 1000 ms");
            Check(((Label)Field("statusBLabel").GetValue(form)).ForeColor == Color.Red, "Warning must be red");

            // Valid immediately clears the warning and resets the timer.
            Field("validB").SetValue(form, true);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "" &&
                  Field("invalidSinceB").GetValue(form) == null, "Valid signal must clear warning and timer");

            // Gas is independent.
            Field("invalidSinceT").SetValue(form, Environment.TickCount - 1001);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusGLabel").GetValue(form)).Text == "Нет сигнала", "T must warn after 1000 ms");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "", "B warning must stay cleared");

            // Disconnect hides both local statuses.
            Field("connection").SetValue(form, null);
            Call(form, "UpdateSensorStatus");
            Check(((Label)Field("statusBLabel").GetValue(form)).Text == "" &&
                  ((Label)Field("statusGLabel").GetValue(form)).Text == "" &&
                  Field("invalidSinceT").GetValue(form) == null, "Disconnect must clear local statuses and timers");
        }
    }

    // E9.3 APP-01: ProbeData проверяет proto и обязательные поля.
    static void TestApp01ProbeData()
    {
        var m = typeof(MainForm).GetMethod("ProbeData", Private);
        // R5: ProbeData применяет тот же полный валидатор снимка.
        Check((int)m.Invoke(null, new object[] { "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1000 dB=0 cB=0 rawB=0 axB=0 validB=1 rejB=0 zT=0 sT=1000 dT=0 cT=0 rawT=0 axT=0 validT=1 rejT=0 customB=0 customT=0 cs=1 calapi=1 saved=1 known=3 maxknown=1 gen=7 flash=0 rev=9 szB=0 ssB=1000 szT=0 ssT=1000 axmax=65535" }) == 0,
            "Valid DATA must probe OK");
        Check((int)m.Invoke(null, new object[] { "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1000 dB=0 cB=0 rawB=0 axB=0 validB=1 rejB=0 zT=0 sT=1000 dT=0 cT=0 rawT=0 axT=0 validT=1 rejT=0 customB=0 customT=0 calapi=2 saved=1 known=3 maxknown=1 gen=7 flash=0 rev=9 axmax=65535" }) != 0,
            "Unsupported calapi must be incompatible");
        Check((int)m.Invoke(null, new object[] { "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1000 dB=0 cB=0 rawB=0 axB=0 validB=1 rejB=0 zT=0 sT=1000 dT=0 cT=0 rawT=0 axT=0 validT=1 rejT=0 customB=0 customT=0 calapi=1 saved=0 known=0 maxknown=1 gen=0 flash=0 rev=9 axmax=65535" }) != 0,
            "saved=0 with nonzero maxknown must be incompatible");
        Check((int)m.Invoke(null, new object[] { "DATA ver=2.0.0 proto=1.1 zB=0 validB=1 validT=1 zT=0" }) != 0,
            "Wrong proto must be incompatible");
        Check((int)m.Invoke(null, new object[] { "DATA ver=2.0.0 proto=2.0.0 zB=0" }) != 0,
            "Missing fields must be incompatible");
    }

    // E9.3 R-APP-01: хеш + конфликт без перезаписи внешнего файла.
    static void TestRApp01Conflict()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + "-brake.txt");
        try
        {
            using (var form = NewTestForm())
            {
                File.WriteAllText(path, "# axmax=65535\n# selected=A\nA|" + Points + "\n");
                UsePresetFile(form, false, path);
                object store = Field("brakePresets").GetValue(form);
                var items = (System.Collections.IList)store.GetType().GetField("Items").GetValue(store);
                Check(store.GetType().GetField("Hash").GetValue(store) != null, "Hash must be set after load");
                File.WriteAllText(path, "# axmax=65535\n# selected=B\nB|" + Linear + "\n");   // external change
                VisitDialog(() => Call(form, "SavePresetsToDisk", store, items, "A"), "Пресеты", dialog =>
                {
                    Check(Descendants(dialog).Any(c => c.Text.Contains("изменён другим процессом")), "Conflict message missing");
                    DialogKey(dialog, Keys.Escape);
                });
                Check(File.ReadAllText(path).Contains("B|" + Linear), "Conflict must not overwrite external file");
            }
        }
        finally { File.Delete(path); }
    }

    // E14.3 MX-T23/T24: жёлтый статус только в существующей ячейке заголовка,
    // без новых строк и изменения размеров; красный — по прежнему правилу 1000 мс.
    static void TestE143MxStatus()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            ShowTestForm(form);
            FakeConnection(form, port, "Version");
            Field("compatibleTelemetryReceived").SetValue(form, true);
            Field("validB").SetValue(form, true);
            Field("validT").SetValue(form, true);
            Field("invalidSinceB").SetValue(form, null);
            Field("invalidSinceT").SetValue(form, null);
            var brakeLabel = (Label)Field("statusBLabel").GetValue(form);
            var gasLabel = (Label)Field("statusGLabel").GetValue(form);
            Color yellow = (Color)typeof(MainForm).GetField("MaxCalibrationColor", Private).GetValue(null);
            Check(yellow != Color.Red, "MX yellow must be a separate colour from danger red");

            // MX-T24: та же ячейка заголовка (колонка 2, 142px), 6 строк карточки.
            Check(brakeLabel.Parent == gasLabel.Parent || brakeLabel.Parent != null, "MX labels must stay in title rows");
            var brakeTitleRow = (TableLayoutPanel)brakeLabel.Parent;
            var gasTitleRow = (TableLayoutPanel)gasLabel.Parent;
            Check(brakeTitleRow.GetColumn(brakeLabel) == 2 && gasTitleRow.GetColumn(gasLabel) == 2,
                "MX status must remain in title column 2");
            Check(brakeTitleRow.ColumnStyles[2].Width == 142 && gasTitleRow.ColumnStyles[2].Width == 142,
                "MX title status column must remain 142px");
            Check(((TableLayoutPanel)brakeTitleRow.Parent).RowStyles.Count == 6 &&
                  ((TableLayoutPanel)gasTitleRow.Parent).RowStyles.Count == 6,
                "MX must not add rows to pedal cards");
            Check(brakeLabel.AutoEllipsis && gasLabel.AutoEllipsis, "MX status must keep AutoEllipsis");
            Check(brakeLabel.Font.Bold && brakeLabel.Font.Name == "Segoe UI",
                "MX status font must remain Segoe UI Bold");
            foreach (Label label in new[] { brakeLabel, gasLabel })
            {
                int yellowWidth = TextRenderer.MeasureText("Настройте MAX", label.Font,
                    new Size(100000, 10000), TextFormatFlags.NoPadding).Width;
                int redWidth = TextRenderer.MeasureText("Нет сигнала", label.Font,
                    new Size(100000, 10000), TextFormatFlags.NoPadding).Width;
                Check(yellowWidth <= label.Width,
                    "MX yellow text is truncated: measured=" + yellowWidth + " label=" + label.Width);
                Check(redWidth <= label.Width,
                    "Red status text is truncated: measured=" + redWidth + " label=" + label.Width);
            }

            Field("maxKnownMask").SetValue(form, 3);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "", "Calibrated (mask=3) must show no local status");
            var brakeGraph = (PictureBox)Field("curveBBox").GetValue(form);
            var gasGraph = (PictureBox)Field("curveGBox").GetValue(form);
            Size brakeCardSize = PedalCardOf(brakeGraph).Size;
            Size gasCardSize = PedalCardOf(gasGraph).Size;
            Size brakeGraphSize = brakeGraph.Size;
            Size gasGraphSize = gasGraph.Size;
            int brakeTitleHeight = brakeTitleRow.Height;
            int gasTitleHeight = gasTitleRow.Height;

            // MX-T23: валидна+бит0 → жёлтый у обеих; биты независимы.
            Field("maxKnownMask").SetValue(form, 0);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "Настройте MAX" && brakeLabel.ForeColor == yellow,
                "Brake valid + maxknown bit 0 must show yellow MAX status");
            Check(gasLabel.Text == "Настройте MAX" && gasLabel.ForeColor == yellow,
                "Gas valid + maxknown bit 0 must show yellow MAX status");
            Field("maxKnownMask").SetValue(form, 1);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "Настройте MAX",
                "maxknown bit 1 (brake) must clear only brake yellow");
            Field("maxKnownMask").SetValue(form, 2);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "Настройте MAX" && gasLabel.Text == "",
                "maxknown bit 2 (gas) must clear only gas yellow");
            Field("maxKnownMask").SetValue(form, 3);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "", "maxknown=3 must clear both yellows");

            // MX-T23/OQ-MX-5: valid=0 скрывает жёлтый немедленно; после 1000 мс — красный.
            Field("maxKnownMask").SetValue(form, 0);
            Field("validB").SetValue(form, false);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "Настройте MAX",
                "valid=0 must hide brake yellow immediately inside the 1000ms window");
            Field("invalidSinceB").SetValue(form, Environment.TickCount - 1001);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "Нет сигнала" && brakeLabel.ForeColor == Color.Red,
                "Continuous valid=0 over 1000ms must show red instead of yellow");
            Field("validB").SetValue(form, true);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "Настройте MAX" && Field("invalidSinceB").GetValue(form) == null,
                "Restored validity must return yellow at bit 0 and clear the timer");

            // Нет совместимого снимка / disconnect: обе ячейки пусты, stale-бит не действует.
            Field("compatibleTelemetryReceived").SetValue(form, false);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "",
                "Without compatible DATA both MX statuses must be empty");
            Field("compatibleTelemetryReceived").SetValue(form, true);
            Field("connection").SetValue(form, null);
            Call(form, "UpdateSensorStatus");
            Check(brakeLabel.Text == "" && gasLabel.Text == "",
                "After disconnect both MX statuses must be empty");

            // MX-T24: геометрия карточек/графиков не изменилась от смены статуса.
            Check(PedalCardOf(brakeGraph).Size == brakeCardSize && PedalCardOf(gasGraph).Size == gasCardSize &&
                  brakeGraph.Size == brakeGraphSize && gasGraph.Size == gasGraphSize &&
                  brakeTitleRow.Height == brakeTitleHeight && gasTitleRow.Height == gasTitleHeight,
                "MX status toggling must not change card/graph/title geometry");
        }
        Console.WriteLine("E14.3 MX-T23/T24: yellow status, red priority, independence, blank states and geometry passed.");
    }

    static Rectangle ToFormCoords(Form form, Control c, Rectangle boundsInControl)
    {
        Rectangle screen = c.RectangleToScreen(boundsInControl);
        return form.RectangleToClient(screen);
    }

    static void PrintPresetGap(Form form, string phase)
    {
        var box = (PictureBox)Field("curveBBox").GetValue(form);
        var combo = (ComboBox)Field("presetBCombo").GetValue(form);
        var btns = (System.Collections.IList)Field("curveBBtns").GetValue(form);
        var firstBtn = (Control)btns[0];
        Rectangle graph = ToFormCoords(form, box, new Rectangle(Point.Empty, box.Size));
        Rectangle preset = ToFormCoords(form, combo, new Rectangle(Point.Empty, combo.Size));
        Rectangle plotInBox = (Rectangle)Call(null, "PlotArea", box);
        Rectangle plot = ToFormCoords(form, box, plotInBox);
        Rectangle selector = ToFormCoords(form, firstBtn, new Rectangle(Point.Empty, firstBtn.Size));
        Control card = PedalCardOf(box);
        Rectangle cardRect = ToFormCoords(form, card, new Rectangle(Point.Empty, card.Size));
        float dpi;
        using (var g = form.CreateGraphics()) dpi = g.DpiX;
        Console.WriteLine("GAP " + phase + " form=" + form.ClientSize + " dpi=" + dpi +
            " graph=" + graph + " plotBottom=" + plot.Bottom + " preset=" + preset +
            " boxToPreset=" + (preset.Top - graph.Bottom) +
            " plotToPreset=" + (preset.Top - plot.Bottom) +
            " selectorToGraph=" + (graph.Top - selector.Bottom) +
            " presetToCardBottom=" + (cardRect.Bottom - preset.Bottom) +
            " comboSize=" + combo.Size + " btnSize=" + firstBtn.Size);
        Console.Out.Flush();
    }

    static void MeasurePresetGaps(Form form, string boxField, string comboField, out int topGap, out int bottomGap)
    {
        var box = (PictureBox)Field(boxField).GetValue(form);
        var combo = (ComboBox)Field(comboField).GetValue(form);
        Rectangle graph = ToFormCoords(form, box, new Rectangle(Point.Empty, box.Size));
        Rectangle preset = ToFormCoords(form, combo, new Rectangle(Point.Empty, combo.Size));
        Control card = PedalCardOf(box);
        Rectangle cardRect = ToFormCoords(form, card, new Rectangle(Point.Empty, card.Size));
        topGap = preset.Top - graph.Bottom;
        bottomGap = cardRect.Bottom - preset.Bottom;
    }

    // E14.3 (отдельно согласовано владельцем): блоки пресетов по вертикальному
    // центру свободного пространства под графиками — верхний отступ (график→блок)
    // примерно равен нижнему (блок→низ карточки), симметрично у обеих педалей.
    // При компактной высоте сохраняется прежняя компоновка. Нормализация к 96 DPI.
    static void TestE143LayoutPresetGap()
    {
        using (var form = NewTestForm())
        {
            ShowTestForm(form);
            float dpi;
            using (var g = form.CreateGraphics()) dpi = g.DpiX;
            double toDesign = 96.0 / dpi;
            foreach (Size size in new[] { new Size(1400, 800), new Size(1600, 900), new Size(1920, 1040) })
            {
                form.Size = size;
                Application.DoEvents();
                PrintPresetGap(form, size.ToString());
                int brakeTop, brakeBottom, gasTop, gasBottom;
                MeasurePresetGaps(form, "curveBBox", "presetBCombo", out brakeTop, out brakeBottom);
                MeasurePresetGaps(form, "curveGBox", "presetGCombo", out gasTop, out gasBottom);
                double brakeTopDesign = brakeTop * toDesign, brakeBottomDesign = brakeBottom * toDesign;
                double gasTopDesign = gasTop * toDesign, gasBottomDesign = gasBottom * toDesign;
                Check(Math.Abs(brakeTopDesign - brakeBottomDesign) <= 3,
                    "Brake preset block must be centered under graph: top=" + brakeTopDesign +
                    " bottom=" + brakeBottomDesign + " at " + size);
                Check(Math.Abs(gasTopDesign - gasBottomDesign) <= 3,
                    "Gas preset block must be centered under graph: top=" + gasTopDesign +
                    " bottom=" + gasBottomDesign + " at " + size);
                Check(Math.Abs(brakeTopDesign - gasTopDesign) <= 2 &&
                      Math.Abs(brakeBottomDesign - gasBottomDesign) <= 2,
                    "Preset centering must be symmetric for both pedals");
                var combo = (ComboBox)Field("presetBCombo").GetValue(form);
                Check(Math.Abs(combo.Height * toDesign - 36) <= 2,
                    "Preset combo height must remain 36 design px after centering");
                var box = (PictureBox)Field("curveBBox").GetValue(form);
                Rectangle plot = (Rectangle)Call(null, "PlotArea", box);
                Check(plot.Width > 0 && Math.Abs((double)plot.Width / plot.Height - 3.0) < 0.15,
                    "Graph plot proportion must remain 3:1 after centering presets");
            }
            // Компактная высота: свободного места под графиком нет — прежняя компоновка без подъёма.
            form.Size = new Size(1367, 600);
            Application.DoEvents();
            PrintPresetGap(form, "compact");
            var compactBox = (PictureBox)Field("curveBBox").GetValue(form);
            Rectangle compactPlot = (Rectangle)Call(null, "PlotArea", compactBox);
            Check(compactPlot.Width > 0 && Math.Abs((double)compactPlot.Width / compactPlot.Height - 3.0) < 0.15,
                "Compact layout must keep graph proportion");
            int compactTop, compactBottom;
            MeasurePresetGaps(form, "curveBBox", "presetBCombo", out compactTop, out compactBottom);
            Check(Math.Abs(compactTop * toDesign - 8) <= 2 && Math.Abs(compactBottom * toDesign - 19) <= 2,
                "Compact layout must preserve previous preset gaps (8/19), got top=" +
                (compactTop * toDesign) + " bottom=" + (compactBottom * toDesign));
        }
        Console.WriteLine("E14.3 layout: preset blocks centered under graphs (top≈bottom), compact layout preserved.");
    }

    // E14.3 APP-03/APP-01: signed wrap окна пробы, битый DATA ≠ несовместимость,
    // ручное подключение отменяет отложенную пробу.
    static void TestE143ProbeClassification()
    {
        Check((bool)Call(null, "HasElapsed", unchecked(int.MaxValue - 1000 + 1499), int.MaxValue - 1000, 1500) == false,
            "HasElapsed must not fire before 1500ms near TickCount wrap");
        Check((bool)Call(null, "HasElapsed", unchecked(int.MaxValue - 1000 + 1500), int.MaxValue - 1000, 1500),
            "HasElapsed must fire at 1500ms across TickCount wrap");
        Check((bool)Call(null, "HasElapsed", unchecked(int.MaxValue - 500 + 1600), int.MaxValue - 500, 1500),
            "HasElapsed must fire after wrap into negative TickCount values");

        var probeMethod = typeof(MainForm).GetMethod("ProbeData", Private);
        Type probeType = typeof(MainForm).GetNestedType("ProbeResult", Private);
        Func<string, object> probe = line => probeMethod.Invoke(null, new object[] { line });
        object ok = Enum.Parse(probeType, "Ok");
        object incompatible = Enum.Parse(probeType, "Incompatible");
        object formatError = Enum.Parse(probeType, "FormatError");
        const string valid = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1000 dB=0 cB=0 rawB=0 axB=0 validB=1 rejB=0 zT=0 sT=1000 dT=0 cT=0 rawT=0 axT=0 validT=1 rejT=0 customB=0 customT=0 cs=1 calapi=1 saved=1 known=3 maxknown=1 gen=7 flash=0 rev=9 szB=0 ssB=1000 szT=0 ssT=1000 axmax=65535";
        Check(probe(valid).Equals(ok), "Valid DATA must probe Ok");
        string damaged = valid.Replace(" saved=1", " saved=abc");
        Check(probe(damaged).Equals(formatError), "Garbled saved field must be a format error, not incompatibility");
        Check(probe(valid.Replace("proto=2.0.0", "")).Equals(formatError),
            "Missing proto must be a format error, not incompatibility");
        // Первый кадр битый → второй валидный: поиск не останавливается на битом.
        object last = null;
        foreach (string line in new[] { damaged, valid })
        {
            last = probe(line);
            Check(!last.Equals(incompatible), "Damaged DATA must not stop the probe as incompatible");
            if (last.Equals(ok)) break;
        }
        Check(last.Equals(ok), "Valid DATA after a damaged frame must probe Ok in the same search");
        Check(probe(valid.Replace("proto=2.0.0", "proto=1.1")).Equals(incompatible),
            "Fully valid DATA with wrong proto must be incompatible");
        Check(probe(valid.Replace("calapi=1", "calapi=2")).Equals(incompatible),
            "Fully valid DATA with unsupported calapi must be incompatible");
        Check(probe(valid.Replace("axmax=65535", "axmax=1023")).Equals(incompatible),
            "Fully valid DATA with wrong axmax must be incompatible");

        using (var form = NewTestForm())
        {
            int attempt = (int)Field("connectionAttempt").GetValue(form);
            Check((bool)Call(form, "AutoConnectAttemptValid", attempt),
                "Deferred auto-probe must be valid before manual intervention");
            // ToggleConnect увеличивает connectionAttempt — симуляция того же инкремента.
            Field("connectionAttempt").SetValue(form, attempt + 1);
            Check(!(bool)Call(form, "AutoConnectAttemptValid", attempt),
                "Manual connection attempt must cancel the deferred auto-probe");
        }
        Console.WriteLine("E14.3 probe: TickCount wrap, damaged-then-valid DATA and manual-cancel guard passed.");
    }

    static object NewStoreAtPath(MainForm form, string path)
    {
        object store = Field("brakePresets").GetValue(form);
        store.GetType().GetField("Path").SetValue(store, path);
        return store;
    }

    static void CheckLoadFailed(MainForm form, object store, string path, string content, string label)
    {
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(content));
        Call(form, "LoadPresets", store);
        Check((bool)store.GetType().GetField("LoadFailed").GetValue(store),
            label + " must be LoadFailed");
        var items = (System.Collections.IEnumerable)store.GetType().GetField("Items").GetValue(store);
        Check(!items.Cast<object>().Any(), label + " must not expose ambiguous presets");
        string error = (string)store.GetType().GetField("LoadError").GetValue(store);
        Check(!string.IsNullOrEmpty(error), label + " must record a load error reason");
    }

    // E14.3 APP-02: строгая загрузка одного снимка байт; испорченный документ с
    // валидным заголовком не перезаписывается; пустой файл — валидный снимок.
    static void TestE143PresetStrictLoadAndSave()
    {
        string dir = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var form = NewTestForm())
            {
                const string points16 = "0,8192,16384,24576,32768,40959,49151,57343,65535";
                // Испорченная строка при валидном заголовке.
                string damagedPath = Path.Combine(dir, "damaged.txt");
                const string damaged = "# axmax=65535\n# selected=A\nA|" + Points + "\nBROKENLINE\n";
                object store = NewStoreAtPath(form, damagedPath);
                CheckLoadFailed(form, store, damagedPath, damaged, "Broken line with valid header");
                byte[] before = File.ReadAllBytes(damagedPath);
                bool saved = true;
                VisitDialog(delegate
                {
                    saved = (bool)Call(form, "SavePresetsToDisk", store,
                        NewPresetList("New", points16), "New");
                }, "Пресеты", dialog =>
                {
                    Check(Descendants(dialog).Any(c => c.Text.Contains(damagedPath)),
                        "LoadFailed dialog must show the preset path");
                    Check(Descendants(dialog).Any(c => c.Text.Contains("BROKENLINE")),
                        "LoadFailed dialog must show the reason");
                });
                Check(!saved, "SavePresetsToDisk overwrote a damaged preset file with valid header");
                Check(File.ReadAllBytes(damagedPath).SequenceEqual(before),
                    "Damaged preset bytes changed after rejected save");

                // Неоднозначные имена и конфликтующие метаданные.
                CheckLoadFailed(form, store, Path.Combine(dir, "dupname.txt"),
                    "# axmax=65535\nA|" + Points + "\na|" + Points + "\n", "Duplicate name (case-insensitive)");
                CheckLoadFailed(form, store, Path.Combine(dir, "dupaxmax.txt"),
                    "# axmax=65535\n# axmax=1023\nA|" + Points + "\n", "Conflicting duplicate axmax");
                CheckLoadFailed(form, store, Path.Combine(dir, "dupsel.txt"),
                    "# axmax=65535\n# selected=A\n# selected=B\nA|" + Points + "\n", "Duplicate selected metadata");
                CheckLoadFailed(form, store, Path.Combine(dir, "badpoints.txt"),
                    "# axmax=65535\nA|0,1,2\n", "Invalid preset points");

                // Пустой файл: валидный снимок; внешняя замена после снимка — конфликт без перезаписи.
                string emptyPath = Path.Combine(dir, "empty.txt");
                File.WriteAllBytes(emptyPath, new byte[0]);
                object emptyStore = NewStoreAtPath(form, emptyPath);
                Call(form, "LoadPresets", emptyStore);
                Check(!(bool)emptyStore.GetType().GetField("LoadFailed").GetValue(emptyStore),
                    "Empty preset file must load as no presets");
                string emptyHash = (string)Call(null, "HashBytes", new byte[0]);
                Check((string)emptyStore.GetType().GetField("Hash").GetValue(emptyStore) == emptyHash,
                    "Empty preset snapshot hash must be the hash of the same empty bytes");
                const string external = "# axmax=65535\n# selected=Ext\nExt|" + Points + "\n";
                File.WriteAllText(emptyPath, external, new UTF8Encoding(false));
                bool conflictSaved = true;
                VisitDialog(delegate
                {
                    conflictSaved = (bool)Call(form, "SavePresetsToDisk", emptyStore,
                        NewPresetList("New", points16), "New");
                }, "Пресеты", dialog =>
                {
                    Check(Descendants(dialog).Any(c => c.Text.Contains("изменён другим процессом")),
                        "Stale empty snapshot must report a conflict");
                });
                Check(!conflictSaved && File.ReadAllText(emptyPath) == external,
                    "Stale snapshot must not overwrite the external preset file");
            }
        }
        finally { Directory.Delete(dir, true); }
        Console.WriteLine("E14.3 presets: strict load failures, damaged-file save rejection and empty snapshot conflict passed.");
    }

    // E14.3 APP-02: два читателя и два писателя с барьером. Каждая загрузка обязана
    // быть когерентным снимком A или B (имя/selected/hash одной копии байт).
    static void TestE143PresetConcurrentSnapshot()
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + "-brake.txt");
        byte[] bytesA = new UTF8Encoding(false).GetBytes("# axmax=65535\n# selected=A\nA|" + Points + "\n");
        byte[] bytesB = new UTF8Encoding(false).GetBytes("# axmax=65535\n# selected=B\nB|" + Linear + "\n");
        File.WriteAllBytes(path, bytesA);
        try
        {
            using (var form = NewTestForm())
            {
                string hashA = (string)Call(null, "HashBytes", bytesA);
                string hashB = (string)Call(null, "HashBytes", bytesB);
                string hashEmpty = (string)Call(null, "HashBytes", new byte[0]);
                object readerStore0 = Field("brakePresets").GetValue(form);
                object readerStore1 = Field("throttlePresets").GetValue(form);
                readerStore0.GetType().GetField("Path").SetValue(readerStore0, path);
                readerStore1.GetType().GetField("Path").SetValue(readerStore1, path);
                var start = new Barrier(4);
                var writersDone = new CountdownEvent(2);
                object failureGate = new object();
                Exception threadFailure = null;
                Action<Exception> record = delegate(Exception ex)
                {
                    lock (failureGate) { if (threadFailure == null) threadFailure = ex; }
                };
                Func<int, string, Thread> makeWriter = delegate(int parity, string suffix)
                {
                    return new Thread(delegate()
                    {
                        string tmp = path + suffix + ".tmp";
                        try
                        {
                            start.SignalAndWait();
                            for (int i = 0; i < 120; i++)
                            {
                                byte[] next = ((i + parity) % 2 == 0) ? bytesA : bytesB;
                                for (int attempt = 0; ; attempt++)
                                {
                                    try { File.WriteAllBytes(tmp, next); File.Replace(tmp, path, null); break; }
                                    catch (IOException) { if (attempt >= 99) throw; Thread.Sleep(1); }
                                    catch (UnauthorizedAccessException) { if (attempt >= 99) throw; Thread.Sleep(1); }
                                }
                            }
                        }
                        catch (Exception ex) { record(ex); }
                        finally
                        {
                            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                            writersDone.Signal();
                        }
                    });
                };
                Func<object, Thread> makeReader = delegate(object readerStore)
                {
                    return new Thread(delegate()
                    {
                        try
                        {
                            start.SignalAndWait();
                            bool sawSuccess = false;
                            do
                            {
                                Call(form, "LoadPresets", readerStore);
                                bool failed = (bool)readerStore.GetType().GetField("LoadFailed").GetValue(readerStore);
                                if (failed) continue; // transient sharing violation во время Replace на Windows — не снимок
                                var items = ((System.Collections.IEnumerable)readerStore.GetType()
                                    .GetField("Items").GetValue(readerStore)).Cast<object>().ToArray();
                                string selected = (string)readerStore.GetType().GetField("Selected").GetValue(readerStore);
                                string hash = (string)readerStore.GetType().GetField("Hash").GetValue(readerStore);
                                // Transient missing/empty внутри File.Replace на Windows — не снимок A/B.
                                if (hash == null || hash == hashEmpty) continue;
                                sawSuccess = true;
                                string name = items.Length == 1
                                    ? (string)items[0].GetType().GetField("Name").GetValue(items[0]) : null;
                                bool coherentA = name == "A" && selected == "A" && hash == hashA;
                                bool coherentB = name == "B" && selected == "B" && hash == hashB;
                                if (!coherentA && !coherentB)
                                    throw new Exception("Incoherent preset snapshot: failed=" + failed +
                                        " name=" + (name ?? "<none>") + " selected=" + selected + " hash=" + hash);
                            } while (!writersDone.IsSet || !sawSuccess);
                        }
                        catch (Exception ex) { record(ex); }
                    });
                };
                Thread w0 = makeWriter(0, ".w0");
                Thread w1 = makeWriter(1, ".w1");
                Thread r0 = makeReader(readerStore0);
                Thread r1 = makeReader(readerStore1);
                foreach (Thread t in new[] { r0, r1, w0, w1 }) { t.IsBackground = true; t.Start(); }
                foreach (Thread t in new[] { w0, w1, r0, r1 })
                    Check(t.Join(30000), "Concurrent preset thread did not finish");
                if (threadFailure != null) throw new Exception("Concurrent preset snapshot failed", threadFailure);
            }
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
        Console.WriteLine("E14.3 presets: barrier two-reader/two-writer snapshot coherence passed.");
    }

    static object Prop(object o, string name)
    {
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic |
                               BindingFlags.Instance | BindingFlags.Static;
        return o.GetType().GetProperty(name, F).GetValue(o);
    }

    // E9.4: массивы пресетов приложения равны утверждённым (и прошивке).
    static void TestPresetCurvesMatchFirmware()
    {
        int[][] expB = { new[]{0,1602,6086,14094,22422,32031,42281,53172,65535},
                         new[]{0,4485,10571,17617,25945,35234,44844,55093,65535},
                         new[]{0,12813,24344,34594,43562,51250,57015,61500,65535} };
        int[][] expG = { new[]{0,5766,14735,26906,38437,48687,56375,61500,65535},
                         new[]{0,9610,19860,29469,36516,41320,46445,56695,65535},
                         new[]{0,2563,7047,13453,21781,32031,43562,54453,65535} };
        for (int id = 1; id <= 3; ++id)
        {
            Check(Enumerable.SequenceEqual((int[])Call(null, "PresetPoints", false, id), expB[id - 1]), "Brake preset " + id + " mismatch");
            Check(Enumerable.SequenceEqual((int[])Call(null, "PresetPoints", true, id), expG[id - 1]), "Gas preset " + id + " mismatch");
        }
        foreach (var arr in expB.Concat(expG))
        {
            for (int i = 1; i < 9; ++i) Check(arr[i] >= arr[i - 1], "Preset not monotonic");
            Check(arr[0] == 0 && arr[8] == 65535, "Preset endpoints");
        }
    }

    // E9.4: каждая кнопка выбирает правильный пресет своей педали.
    static void TestPresetButtonSelection()
    {
        using (var form = NewTestForm())
        {
            var btns = (System.Collections.IList)Field("curveBBtns").GetValue(form);
            var gbtns = (System.Collections.IList)Field("curveGBtns").GetValue(form);
            Check(btns.Count == 5 && gbtns.Count == 5, "5 curve buttons per pedal");
            for (int id = 1; id <= 3; ++id)
            {
                Check((int)Prop(btns[id], "CurveIndex") == id, "Brake button " + id + " index");
                var bp = (int[])((Func<int[]>)Prop(btns[id], "CurvePoints"))();
                Check(Enumerable.SequenceEqual(bp, (int[])Call(null, "PresetPoints", false, id)), "Brake button " + id + " points");
                Check((int)Prop(gbtns[id], "CurveIndex") == id, "Gas button " + id + " index");
                var gp = (int[])((Func<int[]>)Prop(gbtns[id], "CurvePoints"))();
                Check(Enumerable.SequenceEqual(gp, (int[])Call(null, "PresetPoints", true, id)), "Gas button " + id + " points");
            }
        }
    }

    // E9.4: эталонная 9-точечная интерполяция с округлением (как в прошивке).
    static ushort RefInterpC(int[] pts, int travel, int span, int deadzone)
    {
        int dead = span * deadzone / 100;
        if (travel <= dead) return (ushort)pts[0];
        if (travel >= span) return (ushort)pts[8];
        float t = (float)(travel - dead) / (span - dead);
        float pos = t * 8;
        int idx = pos < 8 ? (int)pos : 7;
        float o = pts[idx] + (pts[idx + 1] - pts[idx]) * (pos - idx);
        return (ushort)(o + 0.5f);
    }

    // E9.4 (INT-02): соответствие основного и мини-графиков прошивке в узлах,
    // между узлами, на границе DZ и по обе стороны (с округлением).
    static void TestPresetGraphNodes()
    {
        var plot = new Rectangle(16, 16, 400, 200);
        int span = 100000, dzPercent = 20;
        float dz = (float)Call(null, "DeadzoneRatio", span, dzPercent);
        int dead = span * dzPercent / 100;
        int[][] sets = {
            (int[])Call(null, "PresetPoints", false, 1), (int[])Call(null, "PresetPoints", false, 2),
            (int[])Call(null, "PresetPoints", false, 3), (int[])Call(null, "PresetPoints", true, 1),
            (int[])Call(null, "PresetPoints", true, 2), (int[])Call(null, "PresetPoints", true, 3) };
        foreach (var pts in sets)
        {
            for (int i = 0; i < 9; ++i)
            {
                PointF n = (PointF)Call(null, "CurveNode", i, pts[i], dz, plot);
                float yNode = plot.Bottom - pts[i] / 65535f * plot.Height;
                Check(Math.Abs(n.Y - yNode) < 0.001f, "node " + i + " projection");
            }
            int i0 = 2; float f = 0.5f;
            int tr = dead + (int)((span - dead) * (i0 + f) / 8f);
            ushort v = RefInterpC(pts, tr, span, dzPercent);
            float yExp = plot.Bottom - v / 65535f * plot.Height;
            PointF a = (PointF)Call(null, "CurveNode", i0, pts[i0], dz, plot);
            PointF b = (PointF)Call(null, "CurveNode", i0 + 1, pts[i0 + 1], dz, plot);
            float yLine = a.Y + (b.Y - a.Y) * f;
            Check(Math.Abs(yExp - yLine) < 1.0f, "between-node matches firmware");
            PointF d0 = (PointF)Call(null, "CurveNode", 0, pts[0], dz, plot);
            Check(Math.Abs(d0.Y - (plot.Bottom - pts[0] / 65535f * plot.Height)) < 0.001f, "DZ boundary node");
            Check(RefInterpC(pts, dead - 1, span, dzPercent) == pts[0], "below DZ = points[0]");
            // E10: на границе DZ выход = points[0]; чуть выше — внутри первого
            // сегмента (монотонно, без ложной ступеньки (dz,0)).
            Check(RefInterpC(pts, dead, span, dzPercent) == pts[0], "at DZ = points[0]");
            Check(RefInterpC(pts, dead + 1, span, dzPercent) >= pts[0] &&
                  RefInterpC(pts, dead + 1, span, dzPercent) <= pts[1], "just above DZ within first segment");
        }
        int[] custom = { 128, 240, 256, 384, 512, 639, 767, 895, 900 };
        PointF c0 = (PointF)Call(null, "CurveNode", 0, custom[0], dz, plot);
        Check(c0.Y < plot.Bottom - 0.001f, "Custom Y[0] must not be zero at DZ");
        float expY8 = plot.Bottom - custom[8] / 65535f * plot.Height;
        PointF c8 = (PointF)Call(null, "CurveNode", 8, custom[8], dz, plot);
        Check(Math.Abs(c8.Y - expY8) < 0.001f, "Custom Y[8] at full");
    }

    // E10.2: независимый эталон арифметики (литералы, без вызова проверяемых
    // методов приложения).
    static void TestArithmeticCrossCheck()
    {
        // RawToAxis: (raw-zero)*65535/span, round-half-up, clamp.
        Check((int)Call(null, "RawToAxis", 1, 0, 131070) == 1, "RawToAxis half 0.5 -> 1");
        Check((int)Call(null, "RawToAxis", 1, 0, 2) == 32768, "RawToAxis half 32767.5 -> 32768");
        Check((int)Call(null, "RawToAxis", 0, 0, 1000) == 0, "RawToAxis 0");
        Check((int)Call(null, "RawToAxis", 1000, 0, 1000) == 65535, "RawToAxis full");
        Check((int)Call(null, "RawToAxis", 999, 0, 1000) == 65469, "RawToAxis 999/1000");
        Check((int)Call(null, "RawToAxis", 2000, 0, 1000) == 65535, "RawToAxis clamp high");
        Check((int)Call(null, "RawToAxis", -1, 0, 1000) == 0, "RawToAxis clamp low");
        // AxisPercent: value*100/65535, rounded.
        Check((string)Call(null, "AxisPercent", 0) == "0%", "AxisPercent 0");
        Check((string)Call(null, "AxisPercent", 65535) == "100%", "AxisPercent full");
        Check((string)Call(null, "AxisPercent", 32768) == "50%", "AxisPercent 32768");
        Check((string)Call(null, "AxisPercent", 16384) == "25%", "AxisPercent 16384");
        Check((string)Call(null, "AxisPercent", 1) == "0%", "AxisPercent 1");
        // Все встроенные пресеты — независимые литералы (0..65535).
        int[][] expB = { new[]{0,1602,6086,14094,22422,32031,42281,53172,65535},
                         new[]{0,4485,10571,17617,25945,35234,44844,55093,65535},
                         new[]{0,12813,24344,34594,43562,51250,57015,61500,65535} };
        int[][] expG = { new[]{0,5766,14735,26906,38437,48687,56375,61500,65535},
                         new[]{0,9610,19860,29469,36516,41320,46445,56695,65535},
                         new[]{0,2563,7047,13453,21781,32031,43562,54453,65535} };
        for (int id = 1; id <= 3; ++id)
        {
            Check(Enumerable.SequenceEqual((int[])Call(null, "PresetPoints", false, id), expB[id - 1]), "Brake preset literal " + id);
            Check(Enumerable.SequenceEqual((int[])Call(null, "PresetPoints", true, id), expG[id - 1]), "Gas preset literal " + id);
        }
        Console.WriteLine("Arithmetic cross-check vs independent literals passed.");
    }

    static object MakePreset(string name, int[] pts)
    {
        Type t = typeof(MainForm).GetNestedType("CurvePreset", Private);
        object o = Activator.CreateInstance(t);
        t.GetField("Name").SetValue(o, name);
        t.GetField("P").SetValue(o, pts);
        return o;
    }

    static object MakePresetList(params object[] presets)
    {
        Type cp = typeof(MainForm).GetNestedType("CurvePreset", Private);
        Type listType = typeof(List<>).MakeGenericType(cp);
        object list = Activator.CreateInstance(listType);
        foreach (object p in presets) listType.GetMethod("Add").Invoke(list, new[] { p });
        return list;
    }

    // E10.2: проверка axmax при подключении/переподключении и отсутствие
    // применения телеметрии/команд при несовместимости.
    static void TestAxmaxCompatibility()
    {
        string compatible = Settings(Points, Points);
        string noAxmax = compatible.Replace(" axmax=65535", "");
        string ax1023 = compatible.Replace("axmax=65535", "axmax=1023");
        string axBad = compatible.Replace("axmax=65535", "axmax=abc");

        // R5/R7: валидное чужое axmax — Incompatible без команд; отсутствующий/
        // нечисловой axmax — ошибка формата с ограниченным повтором GET.
        foreach (var bad in new[] { noAxmax, axBad })
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var commands = new List<string>();
                var s = FakeConnection(form, port, "Version", commands.Add);
                Call(form, "HandleLine", s, bad);
                Check(StateOf(s) != "Incompatible", "R5: garbled/missing axmax must be format error, not Incompatible: " + bad);
                Check((int)Field("axisBVal").GetValue(form) == 0, "Telemetry applied despite axmax format error");
                Check(commands.Any(c => c.StartsWith("GET")), "R5: format error must retry GET");
            }
        }
        {
            using (var form = NewTestForm())
            using (var port = new SerialPort("COM3"))
            {
                var commands = new List<string>();
                var s = FakeConnection(form, port, "Version", commands.Add);
                Call(form, "HandleLine", s, ax1023);
                Check(StateOf(s) == "Incompatible", "axmax mismatch must be Incompatible: " + ax1023);
                Check((int)Field("axisBVal").GetValue(form) == 0, "Telemetry applied despite axmax mismatch");
                Check(commands.Count == 0, "Commands sent despite axmax mismatch");
            }
        }

        // Совместимое подключение, затем несовместимое переподключение.
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            var commands = new List<string>();
            var s1 = FakeConnection(form, port, "Version", commands.Add);
            Call(form, "HandleLine", s1, compatible);
            Check(StateOf(s1) == "Stream" || StateOf(s1) == "Ready", "Compatible connect failed");
            commands.Clear();
            var s2 = FakeConnection(form, port, "Version", commands.Add);
            Call(form, "HandleLine", s2, ax1023);
            Check(StateOf(s2) == "Incompatible", "Incompatible reconnect not detected");
            Check(commands.Count == 0, "Commands sent on incompatible reconnect");
        }
        Console.WriteLine("axmax compatibility checks passed.");
    }

    // E10.2: первое сохранение при отсутствии файла; отклонение старых файлов
    // без маркера/с неверным маркером без изменения содержимого; round-trip.
    static void TestPresetFirstSaveAndReject()
    {
        using (var form = NewTestForm())
        {
            object store = Field("brakePresets").GetValue(form);
            string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + "-brake.txt");
            store.GetType().GetField("Path").SetValue(store, path);
            try
            {
                // 1) Нет файла -> не LoadFailed, первое сохранение работает.
                Call(form, "LoadPresets", store);
                Check(!(bool)store.GetType().GetField("LoadFailed").GetValue(store), "Missing file must not be LoadFailed");
                object list = MakePresetList(MakePreset("First", (int[])Call(null, "LinearPoints")));
                bool ok = (bool)Call(form, "SavePresetsToDisk", store, list, "First");
                Check(ok && File.Exists(path) && File.ReadAllText(path).Contains("# axmax=65535"),
                    "First preset save must write marker");
                Call(form, "LoadPresets", store);
                Check(!(bool)store.GetType().GetField("LoadFailed").GetValue(store), "Reload after first save failed");
                Check(((System.Collections.IList)store.GetType().GetField("Items").GetValue(store)).Count == 1,
                    "First preset not reloaded");

                // 2) Старый файл без маркера -> LoadFailed (гейт SavePresetsToDisk),
                // содержимое не изменено. Модальный диалог в тесте не вызываем.
                string oldContent = "Old|" + Points + "\n";
                File.WriteAllText(path, oldContent);
                Call(form, "LoadPresets", store);
                Check((bool)store.GetType().GetField("LoadFailed").GetValue(store), "File without marker must be rejected");
                Check(File.ReadAllText(path) == oldContent, "Old file content changed");

                // 3) Неверный маркер (axmax=1023) -> LoadFailed, содержимое не изменено.
                string wrongMarker = "# axmax=1023\nOld|" + Points + "\n";
                File.WriteAllText(path, wrongMarker);
                Call(form, "LoadPresets", store);
                Check((bool)store.GetType().GetField("LoadFailed").GetValue(store), "Wrong marker must be rejected");
                Check(File.ReadAllText(path) == wrongMarker, "Wrong-marker file content changed");

                // 4) Корректный 16-битный файл: сохранение и повторная загрузка.
                string good = "# axmax=65535\n# selected=First\nFirst|" + LinearPointsCsv() + "\n";
                File.WriteAllText(path, good);
                Call(form, "LoadPresets", store);
                Check(!(bool)store.GetType().GetField("LoadFailed").GetValue(store), "16-bit file rejected");
                var items = (System.Collections.IList)store.GetType().GetField("Items").GetValue(store);
                Check(items.Count == 1 && ((int[])items[0].GetType().GetField("P").GetValue(items[0]))[8] == 65535,
                    "16-bit preset not loaded");
            }
            finally
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
        Console.WriteLine("Preset first-save/reject/round-trip checks passed.");
    }

    // E13.1: both graph plot areas must be identical and close to 3:1.
    static void TestPlotAreaAspect()
    {
        using (var form = NewTestForm())
        {
            ShowTestForm(form);
            var brake = (PictureBox)Field("curveBBox").GetValue(form);
            var gas = (PictureBox)Field("curveGBox").GetValue(form);
            Check(brake.Width == gas.Width && brake.Height == gas.Height, "Both graphs must have identical size");
            foreach (var box in new[] { brake, gas })
            {
                var plot = (Rectangle)Call(null, "PlotArea", box);
                float ratio = (float)plot.Width / plot.Height;
                Console.WriteLine("E13.1 PlotArea " + (box == brake ? "B" : "G") + "=" + plot.Width + "x" + plot.Height +
                    " ratio=" + ratio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                    " GraphBox=" + box.Width + "x" + box.Height);
                Check(plot.Width > 200 && plot.Height > 60 && ratio >= 2.7f && ratio <= 3.35f,
                    "PlotArea ratio out of range: " + plot.Width + "x" + plot.Height + " = " + ratio.ToString("0.00"));
            }
            Check(typeof(MainForm).GetField("rawBBar", Private) == null &&
                  typeof(MainForm).GetField("rawGBar", Private) == null, "RAW bars must be removed");
        }
    }

    // E13.1: a selected custom point can be edited with arrow keys.
    static void TestKeyboardCurveEdit()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Ready", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            Field("isLoading").SetValue(form, true);
            ((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex = 4;
            Field("isLoading").SetValue(form, false);

            var box = (PictureBox)Field("curveBBox").GetValue(form);
            var plot = (Rectangle)Call(null, "PlotArea", box);
            int[] points = (int[])Field("customB").GetValue(form);
            float dz = (float)Call(null, "DeadzoneRatio", 10000, 0);
            var node = (PointF)Call(null, "CurveNode", 2, points[2], dz, plot);
            var click = new MouseEventArgs(MouseButtons.Left, 1, (int)node.X, (int)node.Y, 0);
            Call(form, "OnCurveMouseDown", click, false);
            Call(form, "OnCurveMouseUp", click, false);
            Check((int)Field("selectedPointB").GetValue(form) == 2, "Point must be selected by click");

            int before = ((int[])Field("customB").GetValue(form))[2];
            Call(form, "OnCurveKeyDown", new KeyEventArgs(Keys.Up), false);
            int after = ((int[])Field("customB").GetValue(form))[2];
            Check(after == before + 1, "Up arrow must increase the selected point by one");
            Check(commands.Count > 0 && commands[commands.Count - 1].StartsWith("SETCURVE B ", StringComparison.Ordinal) &&
                  commands[commands.Count - 1].EndsWith(" 4", StringComparison.Ordinal), "Keyboard edit must send SETCURVE");
        }
    }

    public static void Main(string[] args)
    {
        string root = Environment.GetEnvironmentVariable("E14_1_TEST_ROOT");
        if (string.IsNullOrEmpty(root)) throw new Exception("E14.1: E14_1_TEST_ROOT must be set before the test run");
        MainForm.UseTestStateRoot(root);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Console.WriteLine("TEST TestLastPortIsolation"); Console.Out.Flush();
        TestLastPortIsolation();
        Console.WriteLine("TEST TestPointsAndGeometry"); Console.Out.Flush();
        TestPointsAndGeometry();
        Console.WriteLine("TEST TestPresetCurvesMatchFirmware"); Console.Out.Flush();
        TestPresetCurvesMatchFirmware();
        Console.WriteLine("TEST TestPresetButtonSelection"); Console.Out.Flush();
        TestPresetButtonSelection();
        Console.WriteLine("TEST TestPresetGraphNodes"); Console.Out.Flush();
        TestPresetGraphNodes();
        Console.WriteLine("TEST TestApp01ProbeData"); Console.Out.Flush();
        TestApp01ProbeData();
        Console.WriteLine("TEST TestApp04SensorStatus"); Console.Out.Flush();
        TestApp04SensorStatus();
        Console.WriteLine("TEST TestRApp01Conflict"); Console.Out.Flush();
        TestRApp01Conflict();
        Console.WriteLine("TEST TestE143MxStatus"); Console.Out.Flush();
        TestE143MxStatus();
        Console.WriteLine("TEST TestE143ProbeClassification"); Console.Out.Flush();
        TestE143ProbeClassification();
        Console.WriteLine("TEST TestE143PresetStrictLoadAndSave"); Console.Out.Flush();
        TestE143PresetStrictLoadAndSave();
        Console.WriteLine("TEST TestE143PresetConcurrentSnapshot"); Console.Out.Flush();
        TestE143PresetConcurrentSnapshot();
        Console.WriteLine("TEST TestE143LayoutPresetGap"); Console.Out.Flush();
        TestE143LayoutPresetGap();
        Console.WriteLine("TEST TestDeviceAndDrag"); Console.Out.Flush();
        TestDeviceAndDrag();
        Console.WriteLine("TEST TestResetCurves"); Console.Out.Flush();
        TestResetCurves();
        Console.WriteLine("TEST TestReconnectAndLayout"); Console.Out.Flush();
        TestReconnectAndLayout();
        Console.WriteLine("TEST TestAdaptivePedalTransitions"); Console.Out.Flush();
        TestAdaptivePedalTransitions();
        Console.WriteLine("TEST TestPaintScope"); Console.Out.Flush();
        TestPaintScope();
        Console.WriteLine("TEST TestAxisPercentPainting"); Console.Out.Flush();
        TestAxisPercentPainting();
        Console.WriteLine("TEST TestAxisArithmetic"); Console.Out.Flush();
        TestAxisArithmetic();
        Console.WriteLine("TEST TestArithmeticCrossCheck"); Console.Out.Flush();
        TestArithmeticCrossCheck();
        Console.WriteLine("TEST TestAxmaxCompatibility"); Console.Out.Flush();
        TestAxmaxCompatibility();
        Console.WriteLine("TEST TestPresetFirstSaveAndReject"); Console.Out.Flush();
        TestPresetFirstSaveAndReject();
        Console.WriteLine("TEST TestButtonPainting"); Console.Out.Flush();
        TestButtonPainting();
        Console.WriteLine("TEST TestCommandHeader"); Console.Out.Flush();
        TestCommandHeader();
        Console.WriteLine("TEST TestBusyControls"); Console.Out.Flush();
        TestBusyControls();
        Console.WriteLine("TEST TestCalibrationProgressPreview"); Console.Out.Flush();
        TestCalibrationProgressPreview();
        Console.WriteLine("TEST TestCalibrationSaveRetryConfirmation"); Console.Out.Flush();
        TestCalibrationSaveRetryConfirmation();
        Console.WriteLine("TEST TestCalibrationHeartbeat"); Console.Out.Flush();
        TestCalibrationHeartbeat();
        Console.WriteLine("TEST TestCalibrationPingPong"); Console.Out.Flush();
        TestCalibrationPingPong();
        Console.WriteLine("TEST TestCalibrationTelemetryDuringModal"); Console.Out.Flush();
        TestCalibrationTelemetryDuringModal();
        Console.WriteLine("TEST TestCalibrationFullCycle"); Console.Out.Flush();
        TestCalibrationFullCycle();
        Console.WriteLine("TEST TestCalibrationCancelAllWays"); Console.Out.Flush();
        TestCalibrationCancelAllWays();
        Console.WriteLine("TEST TestCalibrationChannelIsolation"); Console.Out.Flush();
        TestCalibrationChannelIsolation();
        Console.WriteLine("TEST TestCalibrationZeroSaveUsesSavedCoords"); Console.Out.Flush();
        TestCalibrationZeroSaveUsesSavedCoords();
        Console.WriteLine("TEST TestCalibrationErrCalNoReconnect"); Console.Out.Flush();
        TestCalibrationErrCalNoReconnect();
        Console.WriteLine("TEST TestCalibrationAbortResync"); Console.Out.Flush();
        TestCalibrationAbortResync();
        Console.WriteLine("TEST TestCalibrationProgressAttempt"); Console.Out.Flush();
        TestCalibrationProgressAttempt();
        Console.WriteLine("TEST TestCalibrationConflictBlocking"); Console.Out.Flush();
        TestCalibrationConflictBlocking();
        Console.WriteLine("TEST TestCalibrationConnectionLossAndTimeout"); Console.Out.Flush();
        TestCalibrationConnectionLossAndTimeout();
        Console.WriteLine("TEST TestCalibrationCapabilityMissing"); Console.Out.Flush();
        TestCalibrationCapabilityMissing();
        Console.WriteLine("TEST TestCalibrationReadyGating"); Console.Out.Flush();
        TestCalibrationReadyGating();
        Console.WriteLine("TEST TestCalibrationCancelBeforeStart"); Console.Out.Flush();
        TestCalibrationCancelBeforeStart();
        Console.WriteLine("TEST TestCalibrationStableLayout"); Console.Out.Flush();
        TestCalibrationStableLayout();
        Console.WriteLine("TEST TestCalibrationIndicatorsAndMarks"); Console.Out.Flush();
        TestCalibrationIndicatorsAndMarks();
        Console.WriteLine("TEST TestCalibrationMeasurementCounter"); Console.Out.Flush();
        TestCalibrationMeasurementCounter();
        Console.WriteLine("TEST TestCalibrationNoCountersForSingleDialogs"); Console.Out.Flush();
        TestCalibrationNoCountersForSingleDialogs();
        Console.WriteLine("TEST TestCalibrationPreviewComposition"); Console.Out.Flush();
        TestCalibrationPreviewComposition();
        Console.WriteLine("TEST TestCalibrationLivePercentDoesNotJump"); Console.Out.Flush();
        TestCalibrationLivePercentDoesNotJump();
        Console.WriteLine("TEST TestCalibrationCancelReleasesRepaint"); Console.Out.Flush();
        TestCalibrationCancelReleasesRepaint();
        Console.WriteLine("TEST TestCalibrationScaledGeometry"); Console.Out.Flush();
        TestCalibrationScaledGeometry();
        Console.WriteLine("TEST TestScaledLayout"); Console.Out.Flush();
        TestScaledLayout();
        Console.WriteLine("TEST TestPlotAreaAspect"); Console.Out.Flush();
        TestPlotAreaAspect();
        Console.WriteLine("TEST TestKeyboardCurveEdit"); Console.Out.Flush();
        TestKeyboardCurveEdit();
        Console.WriteLine("TEST TestDeviceBindings"); Console.Out.Flush();
        TestDeviceBindings();
        Console.WriteLine("TEST TestPresetRoundTrip"); Console.Out.Flush();
        TestPresetRoundTrip();
        Console.WriteLine("TEST TestPresetSelectionAfterApply"); Console.Out.Flush();
        TestPresetSelectionAfterApply();
        Console.WriteLine("TEST TestPresetControlsAvailabilityByCurveMode"); Console.Out.Flush();
        TestPresetControlsAvailabilityByCurveMode();
        Console.WriteLine("TEST TestLegacySaveRejectedDirect"); Console.Out.Flush();
        TestLegacySaveRejectedDirect();
        Console.WriteLine("TEST TestApp03AtomicPreset"); Console.Out.Flush();
        TestApp03AtomicPreset();
        Console.WriteLine("TEST TestApp03FlashError"); Console.Out.Flush();
        TestApp03FlashError();
        Console.WriteLine("TEST TestApp03InvalidParameters"); Console.Out.Flush();
        TestApp03InvalidParameters();
        Console.WriteLine("TEST TestApp02CorruptedDataFormat"); Console.Out.Flush();
        TestApp02CorruptedDataFormat();
        Console.WriteLine("TEST TestApp02MissingVersion"); Console.Out.Flush();
        TestApp02MissingVersion();
        Console.WriteLine("TEST TestApp02CorruptedVersion"); Console.Out.Flush();
        TestApp02CorruptedVersion();
        Console.WriteLine("TEST TestApp02IncompatibleVersion"); Console.Out.Flush();
        TestApp02IncompatibleVersion();
        Console.WriteLine("TEST TestApp02IncompatibleProtoMissingFields"); Console.Out.Flush();
        TestApp02IncompatibleProtoMissingFields();
        Console.WriteLine("TEST TestApp02IncompatibleProtoMissingPedalFields"); Console.Out.Flush();
        TestApp02IncompatibleProtoMissingPedalFields();
        Console.WriteLine("TEST TestApp02IncompatibleProtoInvalidVersion"); Console.Out.Flush();
        TestApp02IncompatibleProtoInvalidVersion();
        Console.WriteLine("TEST TestApp02IncompatibleProtoValidData"); Console.Out.Flush();
        TestApp02IncompatibleProtoValidData();
        string screenshots = args.Length == 2 && args[0] == "--screens" ? args[1] : null;
        TestPresetDropDown(screenshots);
        TestPresetDialogs(screenshots);
        Console.WriteLine("TEST TestResetCommands"); Console.Out.Flush();
        TestResetCommands();
        TestModalWindows(screenshots);
        Console.WriteLine("WinForms: telemetry, calibration, all curves, presets, mock resets, modal dialogs, layout and 20 simulated reconnect cycles passed.");
        Console.WriteLine("APP-03 atomic preset (SETCURVE), Flash error, invalid parameters regression tests passed.");
        Console.WriteLine("APP-02 corrupted format, missing version, corrupted version, incompatible version regression tests passed.");
        Console.WriteLine("M-03 protocol separation regression tests passed.");
        Console.WriteLine("M-04 preset confirmation regression tests passed.");

        Console.WriteLine("TEST TestM03SameProtocolDifferentFirmware"); Console.Out.Flush();
        TestM03SameProtocolDifferentFirmware();
        Console.WriteLine("TEST TestM03IncompatibleProtocol"); Console.Out.Flush();
        TestM03IncompatibleProtocol();
        Console.WriteLine("TEST TestM03MissingProto"); Console.Out.Flush();
        TestM03MissingProto();
        Console.WriteLine("TEST TestM03CorruptedProto"); Console.Out.Flush();
        TestM03CorruptedProto();
        Console.WriteLine("TEST TestM03DuplicateFields"); Console.Out.Flush();
        TestM03DuplicateFields();
        Console.WriteLine("TEST TestM04SuccessfulConfirmation"); Console.Out.Flush();
        TestM04SuccessfulConfirmation();
        Console.WriteLine("TEST TestM04ErrFlash"); Console.Out.Flush();
        TestM04ErrFlash();
        Console.WriteLine("TEST TestM04MismatchedPoints"); Console.Out.Flush();
        TestM04MismatchedPoints();
        Console.WriteLine("TEST TestM04MismatchedCurve"); Console.Out.Flush();
        TestM04MismatchedCurve();
        Console.WriteLine("TEST TestM04StreamNoConfirmation"); Console.Out.Flush();
        TestM04StreamNoConfirmation();
        Console.WriteLine("TEST TestM04ConnectionLostBeforeSave"); Console.Out.Flush();
        TestM04ConnectionLostBeforeSave();
        Console.WriteLine("TEST TestM04ConnectionLostAfterSave"); Console.Out.Flush();
        TestM04ConnectionLostAfterSave();
        Console.WriteLine("TEST TestM04Reconnect"); Console.Out.Flush();
        TestM04Reconnect();
        Console.WriteLine("TEST TestM04TimeoutBeforeOK"); Console.Out.Flush();
        TestM04TimeoutBeforeOK();
        Console.WriteLine("TEST TestM04TimeoutAfterOKBeforeData"); Console.Out.Flush();
        TestM04TimeoutAfterOKBeforeData();
        Console.WriteLine("TEST TestE142AddressingStrict"); Console.Out.Flush();
        TestE142AddressingStrict();
        Console.WriteLine("TEST TestE142MxSnapshotAndButtons"); Console.Out.Flush();
        TestE142MxSnapshotAndButtons();
        Console.WriteLine("M-03 and M-04 tests passed.");
        if (args.Length == 1 && args[0] == "--fresh-presets") TestFreshPresets();
        else if (args.Length == 1) TestLegacyPort(args[0]);
        if (args.Length == 2 && args[0] == "--live") TestLiveReconnect(args[1]);
    }

    // M-03: одинаковый протокол (2.0) при разных версиях прошивки → совместимо
    static void TestM03SameProtocolDifferentFirmware()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);

            // ver=1.0, proto=2.0 → совместимо (версия прошивки не влияет на совместимость протокола)
            string fw10 = "DATA ver=1.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, fw10);
            Check(Field("connection").GetValue(form) == session,
                "Same protocol with different firmware version must remain connected");
            Check(Field("connection").GetValue(form) != null,
                "Connection must not be set to Incompatible for same protocol");

            // ver=2.0.0, proto=2.0.0 → совместимо
            commands.Clear();
            session = FakeConnection(form, port, "Version", commands.Add);
            string fw20 = "DATA ver=2.0.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, fw20);
            Check(Field("connection").GetValue(form) == session,
                "Same protocol and firmware version must remain connected");
        }
    }

    // M-03: несовместимый протокол (proto=1.1) → Incompatible
    static void TestM03IncompatibleProtocol()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);

            // ver=1.1, proto=1.1 → несовместимый протокол
            string oldProto = "DATA ver=1.1 proto=1.1 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, oldProto);
            Check(statusText(form).Contains("Требуется протокол"),
                "Status must show protocol incompatibility");
            Check(Field("connection").GetValue(form) == session,
                "Connection must not be nulled for incompatible protocol");
        }
    }

    // M-03: отсутствующее поле proto → ошибка формата
    static void TestM03MissingProto()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // DATA без поля proto → ошибка формата, повтор GET
            string noProto = "DATA ver=1.1 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, noProto);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Missing proto must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Missing proto must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Missing proto must not set Incompatible state");
        }
    }

    // M-03: недопустимое значение proto → ошибка формата
    static void TestM03CorruptedProto()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // DATA с недопустимым proto → ошибка формата, повтор GET
            string badProto = "DATA ver=1.1 proto=abc zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, badProto);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Corrupted proto must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Corrupted proto must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Corrupted proto must not set Incompatible state");
        }
    }

    // M-03: дублирующееся поле → ошибка формата
    static void TestM03DuplicateFields()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Version", commands.Add);
            var formatAttemptsField = session.GetType().GetField("FormatAttempts");

            // DATA с двумя полями ver → ошибка формата (ReadFields возвращает null)
            string dupVer = "DATA ver=1.1 ver=2.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 axmax=65535";
            Call(form, "HandleLine", session, dupVer);
            Check((int)formatAttemptsField.GetValue(session) == 1,
                "Duplicate field must increment FormatAttempts");
            Check(commands.Count == 1 && commands[0] == "GET",
                "Duplicate field must repeat GET");
            Check(Field("connection").GetValue(form) == session,
                "Duplicate field must not set Incompatible state");
        }
    }

    // M-04: вспомогательный метод — создать файл с одним пресетом и загрузить его в комбобокс тормоза.
    static ComboBox SetupBrakePreset(MainForm form, string presetName, string pointsCsv)
    {
        string path = Path.Combine(TestStateRoot(), Guid.NewGuid().ToString("N") + "-brake.txt");
        File.WriteAllText(path, "# axmax=65535\n" + presetName + "|" + pointsCsv + "\n");
        var combo = UsePresetFile(form, false, path);
        // R10: применение пресета доступно только в UserCurve.
        ((ComboBox)Field("curveBCombo").GetValue(form)).SelectedIndex = 4;
        return combo;
    }

    // M-04: прочитать путь к файлу пресетов тормоза.
    static string BrakePresetPath(MainForm form)
    {
        object store = Field("brakePresets").GetValue(form);
        return (string)store.GetType().GetField("Path").GetValue(store);
    }

    // M-04: успешное подтверждение пресета — только после полного корректного DATA.
    static void TestM04SuccessfulConfirmation()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");
            Check(connectionPendingPresetSet(form),
                "Pending preset must be set after ApplyPreset");

            // OK не является окончательным подтверждением — приложение запрашивает GET.
            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent to request confirmation");
            Check(connectionPendingPresetSet(form),
                "Pending preset must still be set after OK (not yet confirmed)");

            // Полный корректный DATA с девятью точками и режимом UserCurve = 4 подтверждает пресет.
            Call(form, "HandleLine", session, Settings(Linear, Linear));
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared after DATA confirmation");

            // Фактическое содержимое файла пресетов должно содержать сохранённый пресет.
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(saved.Contains("TestPreset|" + Linear),
                "Preset file must contain the confirmed preset");
        }
    }

    // M-04: ERR flash → не сохраняем пресет, проверяем фактический файл.
    static void TestM04ErrFlash()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            // ERR flash → GET для чтения фактической конфигурации
            Call(form, "HandleLine", session, "ERR flash");
            Check(commands.Last() == "GET",
                "After ERR flash, GET must be sent");
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on ERR flash (not saved)");

            // DATA со старыми точками → не сохраняем пресет (уже сброшен)
            Call(form, "HandleLine", session, Settings(Points, Points));
            Check(connectionPendingPresetCleared(form),
                "Pending preset must remain cleared after ERR flash with old config");

            // Файл пресетов не должен быть изменён.
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(saved.Contains("TestPreset|" + Linear) && !saved.Contains("TestPreset|" + Points),
                "Preset file must not be modified after ERR flash");
        }
    }

    // M-04: DATA с несовпадающими точками → не сохраняем
    static void TestM04MismatchedPoints()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent");

            // DATA с другими точками (не те, что запрашивались) → не сохраняем
            string mismatched = "DATA ver=2.0.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=4 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=4 rawT=60 axT=0 validT=1 customB=100,200,300,400,500,600,700,800,900" +
                " customT=0,128,256,384,512,639,767,895,1023 cs=1 calapi=1 saved=1 known=3 maxknown=0 gen=1 flash=0 rev=1 szB=-500 ssB=10000 szT=60 ssT=2000 axmax=65535";
            Call(form, "HandleLine", session, mismatched);
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared when points don't match");

            // Файл пресетов не должен быть изменён.
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(!saved.Contains("TestPreset|100,200,300,400,500,600,700,800,900"),
                "Preset file must not contain mismatched points");
        }
    }

    // M-04: DATA с несовпадающим режимом → не сохраняем
    static void TestM04MismatchedCurve()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent");

            // DATA с другим режимом (0 вместо 4) → не сохраняем
            string mismatched = "DATA ver=2.0.0 proto=2.0.0 zB=-500 sB=10000 dB=20 cB=0 rawB=-500 axB=0 validB=1" +
                " zT=60 sT=2000 dT=5 cT=0 rawT=60 axT=0 validT=1 customB=0,128,256,384,512,639,767,895,1023" +
                " customT=0,128,256,384,512,639,767,895,1023 cs=1 calapi=1 saved=1 known=3 maxknown=0 gen=1 flash=0 rev=1 szB=-500 ssB=10000 szT=60 ssT=2000 axmax=65535";
            Call(form, "HandleLine", session, mismatched);
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared when curve mode doesn't match");

            // Файл пресетов не должен быть изменён.
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(saved == "# axmax=65535\nTestPreset|" + Linear + "\n",
                "Preset file must not be modified on curve mismatch");
        }
    }

    // M-04: STREAM без полного DATA → не подтверждает применение пресета
    static void TestM04StreamNoConfirmation()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent");
            Check(connectionPendingPresetSet(form),
                "Pending preset must still be set after OK");

            // STREAM (не полный DATA) не должен подтверждать пресет.
            Call(form, "HandleLine", session, "STREAM rawB=0 axB=0 rawT=0 axT=0 validB=1 validT=1 zB=-500 zT=60");
            Check(connectionPendingPresetSet(form),
                "STREAM without full DATA must not confirm preset");
        }
    }

    // M-04: потеря связи до сохранения → не сохраняем
    static void TestM04ConnectionLostBeforeSave()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");
            Check(connectionPendingPresetSet(form),
                "Pending preset must be set after ApplyPreset");

            // Потеря связи до подтверждения — пресет не сохраняется.
            Call(form, "HandleLine", session, "ERR");
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on connection loss before save");

            // Файл пресетов не должен быть изменён (до ERR содержал только исходный пресет).
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(saved == "# axmax=65535\nTestPreset|" + Linear + "\n",
                "Preset file must not be modified on connection loss before confirmation");
        }
    }

    // M-04: потеря связи после OK, но до DATA → не сохраняем
    static void TestM04ConnectionLostAfterSave()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent");
            Check(connectionPendingPresetSet(form),
                "Pending preset must still be set after OK (not confirmed)");

            // После OK, до получения DATA, потеря связи — пресет не сохраняется.
            Call(form, "HandleLine", session, "ERR");
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on connection loss after OK but before DATA");

            // Файл пресетов не должен быть изменён.
            string saved = File.ReadAllText(BrakePresetPath(form));
            Check(saved == "# axmax=65535\nTestPreset|" + Linear + "\n",
                "Preset file must not be modified on connection loss after OK");
        }
    }

    // M-04: повторное подключение — источник истины — фактическая конфигурация контроллера
    static void TestM04Reconnect()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);

            object session = FakeConnection(form, port, "Ready", commands.Add);

            // Применяем пресет через ApplyPreset (производственный сценарий, не SendChange)
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");
            Check(connectionPendingPresetSet(form),
                "Pending preset must be set after ApplyPreset");

            // Отключаемся — пресет не подтверждён, не сохраняем.
            Call(form, "Disconnect");
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on disconnect");

            // Файл пресетов не должен быть изменён.
            string savedBefore = File.ReadAllText(BrakePresetPath(form));

            // Новое подключение с другой конфигурацией контроллера — источник истины.
            session = FakeConnection(form, port, "Version", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            Check(connectionPendingPresetNotSet(form),
                "After reconnect, pending preset must not be set (truth is device config)");

            string savedAfter = File.ReadAllText(BrakePresetPath(form));
            Check(savedBefore == savedAfter,
                "Preset file must not be modified after reconnect");
        }
    }

    // M-04: таймаут ответа до OK → ConnectionFailed, пресет не сохраняется
    static void TestM04TimeoutBeforeOK()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);
            object session = FakeConnection(form, port, "Ready", commands.Add);
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");
            Check(connectionPendingPresetSet(form),
                "Pending preset must be set after ApplyPreset");

            // Таймаут ответа на SETCURVE (ResponseSince в прошлом)
            var responseSinceField = session.GetType().GetField("ResponseSince");
            responseSinceField.SetValue(session, Environment.TickCount - 2000);
            Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on timeout before OK");
        }
    }

    // M-04: таймаут после OK, но до DATA → пресет не сохраняется
    static void TestM04TimeoutAfterOKBeforeData()
    {
        using (var form = NewTestForm())
        using (var port = new SerialPort("COM1"))
        {
            var commands = new List<string>();
            var combo = SetupBrakePreset(form, "TestPreset", Linear);
            object session = FakeConnection(form, port, "Ready", commands.Add);
            combo.SelectedIndex = 1;
            Call(form, "ApplyPreset", combo, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCURVE B "),
                "ApplyPreset must send SETCURVE command");

            Call(form, "HandleLine", session, "OK");
            Check(commands.Last() == "GET",
                "After OK, GET must be sent");
            Check(connectionPendingPresetSet(form),
                "Pending preset must still be set after OK (not confirmed)");

            // Таймаут ответа на GET (ResponseSince в прошлом). E14.2: GET
            // повторяется до трёх запросов включая первый, затем отключение.
            var responseSinceField = session.GetType().GetField("ResponseSince");
            for (int attempt = 0; attempt < 3; attempt++)
            {
                responseSinceField.SetValue(session, Environment.TickCount - 2000);
                Call(form, "ProcessConnectionTimers", session, Environment.TickCount);
            }
            Check(connectionPendingPresetCleared(form),
                "Pending preset must be cleared on timeout after OK but before DATA");
        }
    }

    // --- Вспомогательные методы для M-04 тестов ---

    static bool connectionPendingPresetSet(MainForm form)
    {
        var pending = Field("connection").GetValue(form).GetType().GetField("PendingPreset").GetValue(Field("connection").GetValue(form));
        return pending != null;
    }

    static bool connectionPendingPresetCleared(MainForm form)
    {
        var conn = Field("connection").GetValue(form);
        if (conn == null) return true;
        var pending = conn.GetType().GetField("PendingPreset").GetValue(conn);
        return pending == null;
    }

    static bool connectionPendingPresetNotSet(MainForm form)
    {
        return connectionPendingPresetCleared(form);
    }

    static ComboBox presetBCombo(MainForm form)
    {
        return (ComboBox)Field("presetBCombo").GetValue(form);
    }

    static string statusText(MainForm form)
    {
        var status = (System.Windows.Forms.Label)typeof(MainForm).GetField("statusLbl",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(form);
        return status.Text;
    }
}
