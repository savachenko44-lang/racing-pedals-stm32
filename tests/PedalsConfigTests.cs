using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

static class PedalsConfigTests
{
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    const string Points = "128,240,256,384,512,639,767,895,900";
    const string Linear = "0,128,256,384,512,639,767,895,1023";

    static object Call(MainForm form, string name, params object[] args)
    {
        return typeof(MainForm).GetMethod(name, Private).Invoke(form, args);
    }

    static FieldInfo Field(string name)
    {
        return typeof(MainForm).GetField(name, Private);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void TestPointsAndGeometry()
    {
        var args = new object[] { Points, null };
        Check((bool)Call(null, "TryPoints", args) && ((int[])args[1])[8] == 900, "Nine points failed to parse");
        foreach (string invalid in new[] { "0,256,512,768,1023", Points + ",0", Points.Replace("128", "1024") })
            Check(!(bool)Call(null, "TryPoints", invalid, null), "Invalid points accepted");

        var zone = (float)Call(null, "DeadzoneRatio", 1001, 20);
        Check(Math.Abs(zone - 200f / 1001) < 0.00001, "Dead zone must use the same integer counts as firmware");
        var first = (PointF)Call(null, "CurveNode", 0, 128, 0.2f, 400, 200);
        var second = (PointF)Call(null, "CurveNode", 1, 240, 0.2f, 400, 200);
        var last = (PointF)Call(null, "CurveNode", 8, 900, 0.2f, 400, 200);
        Check(Math.Abs(first.X - 96) < 0.001 && Math.Abs(second.X - 136) < 0.001 &&
            Math.Abs(last.X - 416) < 0.001, "Incorrect node projection");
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
        string idleB = brakeMode == 4 ? brake.Split(',')[0] : "0";
        string idleT = throttleMode == 4 ? throttle.Split(',')[0] : "0";
        return "DATA ver=1.1 zB=-500 sB=10000 dB=20 cB=" + brakeMode + " rawB=-500 axB=" + idleB + " validB=1" +
            " zT=60 sT=2000 dT=5 cT=" + throttleMode + " rawT=60 axT=" + idleT + " validT=1 customB=" + brake + " customT=" + throttle;
    }

    static void TestDeviceAndDrag()
    {
        using (var form = new MainForm())
        using (var closedPort = new SerialPort("COM1"))
        {
            object legacy = FakeConnection(form, closedPort, "Version");
            Call(form, "HandleLine", legacy, "DATA customB=0,256,512,768,1023");
            Check(!(bool)Call(form, "SendChange", "CAL0 B", null), "The app must block writes to firmware 1.0");

            object session = FakeConnection(form, closedPort, "Refreshing");
            Call(form, "HandleLine", session, Settings(Points, Points, 4, 0));
            Check((int)Field("axisBVal").GetValue(form) == 128 && (bool)Field("validB").GetValue(form), "GET was not applied");
            Check(((Label)Field("restBLabel").GetValue(form)).Text.StartsWith("В покое:"), "Missing idle indicator");
            Call(form, "HandleLine", session, "STREAM rawB=-500 axB=0 rawT=0 axT=0 validB=0 validT=0 zB=-500 zT=0");
            Check(!(bool)Field("validB").GetValue(form) && (int)Field("axisBVal").GetValue(form) == 0, "Loss of signal not applied");

            var box = (PictureBox)Field("curveBBox").GetValue(form);
            box.Dock = DockStyle.None;
            box.Size = new Size(432, 232);
            PointF node = (PointF)Call(null, "CurveNode", 0, 128, 0.2f, box.Width - 32, box.Height - 32);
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
            var move = new MouseEventArgs(MouseButtons.Left, 0, 300, 16, 0);
            Call(form, "OnCurveMouseMove", move, false);
            Check(Field("connection").GetValue(form) == session, "Dragging tried to write to the closed test port");
            Check(((int[])Field("customB").GetValue(form))[0] == 1023, "The first point must be vertically editable");
            Call(form, "OnCurveMouseUp", move, false);
            Check(Field("connection").GetValue(form) == null, "The changed point was not submitted on release");
        }
    }

    static void TestResetCurves()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        const string presets = "# selectedB=Test\n# selectedT=Test\nTest|" + Points + "\n";
        File.WriteAllText(path, presets);
        try
        {
            using (var form = new MainForm())
            using (var port = new SerialPort("COM1"))
            {
                var commands = new List<string>();
                Field("presetFilePath").SetValue(form, path);
                Call(form, "LoadPresets");
                Call(form, "RefreshPresetCombos");
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                var brake = (Button)Field("resetCurveBBtn").GetValue(form);
                var throttle = (Button)Field("resetCurveGBtn").GetValue(form);
                Call(form, "HandleLine", session, Settings(Points, Points, 4, 1));
                Check(brake.Enabled && !throttle.Enabled, "Reset must be available only for an active USER curve");
                Call(form, "ResetCustomCurve", true);
                Check(commands.Count == 0, "Reset in another mode sent a command");
                Call(form, "ResetCustomCurve", false);
                Check(commands.Count == 1 && commands[0] == "SETCUSTOM B " + Linear, "Brake reset must only write the brake points");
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
                Check(commands.Count == 3 && commands[2] == "SETCUSTOM T " + Linear, "Throttle reset must only write the throttle points");
                Call(form, "HandleLine", session, "ERR flash");
                Call(form, "HandleLine", session, Settings(Linear, Points));
                Check(commands.Count == 4 && commands[3] == "GET" &&
                    ((int[])Field("customG").GetValue(form))[0] == 128 &&
                    ((Label)Field("commandLbl").GetValue(form)).Text == "ERR flash", "Failed reset must reload and retain the diagnostic");
                Check(File.ReadAllText(path) == presets, "Reset changed saved presets");
            }
        }
        finally { File.Delete(path); }
    }

    static void TestReconnectAndLayout()
    {
        using (var form = new MainForm())
        using (var port = new SerialPort("COM3"))
        {
            Field("autoConnectEnabled").SetValue(form, false);
            var status = (Label)Field("statusLbl").GetValue(form);
            var result = (Label)Field("commandLbl").GetValue(form);
            var rightGraph = (PictureBox)Field("curveGBox").GetValue(form);
            string aborted = "Операция ввода/вывода была прервана из-за завершения потока команд или по запросу приложения";
            foreach (var size in new[] { new Size(800, 620), new Size(980, 720), new Size(1366, 768) })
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
            Check(!(bool)Call(form, "SendChange", "SETCUSTOM B " + Linear, null) && result.Text.Length == 0,
                "A write cancelled by USB removal was shown as a critical error");
            Call(form, "FinishReader", failing, null);
            Check(Field("closingConnection").GetValue(form) == null, "The cancelled write left the connection stuck");
        }
    }

    static void TestLegacyPort(string port)
    {
        using (var form = new MainForm())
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
        using (var form = new MainForm())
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
                Check(command.Text.Length == 0, "Live reconnection left a stale diagnostic");
                if (i == 5) Field("autoConnectEnabled").SetValue(form, false);
                Call(form, "Disconnect");
                Check(WaitFor(() => Field("closingConnection").GetValue(form) == null, 3000),
                    "The old reader did not release the COM port");
            }
            timer.Stop();
        }
        Console.WriteLine("Live COM port: six automatic connections and clean closes on firmware 1.1.");
    }

    [STAThread]
    public static void Main(string[] args)
    {
        TestPointsAndGeometry();
        TestDeviceAndDrag();
        TestResetCurves();
        TestReconnectAndLayout();
        Console.WriteLine("WinForms: drag, reset, bounded layout and 20 simulated USB disconnect/reconnect cycles passed.");
        if (args.Length == 1) TestLegacyPort(args[0]);
        if (args.Length == 2 && args[0] == "--live") TestLiveReconnect(args[1]);
    }
}
