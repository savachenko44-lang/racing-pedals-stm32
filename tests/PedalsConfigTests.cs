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
        var plot = new Rectangle(16, 16, 400, 200);
        var first = (PointF)Call(null, "CurveNode", 0, 128, 0.2f, plot);
        var second = (PointF)Call(null, "CurveNode", 1, 240, 0.2f, plot);
        var last = (PointF)Call(null, "CurveNode", 8, 900, 0.2f, plot);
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
            Check(((int[])Field("customB").GetValue(form))[0] == 1023, "The first point must be vertically editable");
            Call(form, "OnCurveMouseUp", move, false);
            Check(Field("connection").GetValue(form) == null, "The changed point was not submitted on release");
        }
    }

    static void TestResetCurves()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        const string presets = "# selected=Test\nTest|" + Points + "\n";
        File.WriteAllText(path + "-brake.txt", presets);
        File.WriteAllText(path + "-throttle.txt", presets);
        try
        {
            using (var form = new MainForm())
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
        using (var form = new MainForm())
        using (var port = new SerialPort("COM3"))
        {
            Field("autoConnectEnabled").SetValue(form, false);
            var status = (Label)Field("statusLbl").GetValue(form);
            var result = (Label)Field("commandLbl").GetValue(form);
            var rightGraph = (PictureBox)Field("curveGBox").GetValue(form);
            string aborted = "Операция ввода/вывода была прервана из-за завершения потока команд или по запросу приложения";
            var reset = (Button)Field("resetBtn").GetValue(form);
            foreach (var size in new[] { new Size(800, 620), new Size(980, 720), new Size(1366, 768), new Size(1920, 1032) })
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
            Check(!(bool)Call(form, "SendChange", "SETCUSTOM B " + Linear, null) && result.Text.Length == 0,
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

    static void TestPaintScope()
    {
        using (var form = new MainForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points));
            Call(form, "UpdateTelemetryUI");
            Application.DoEvents();
            var brake = (PictureBox)Field("curveBBox").GetValue(form);
            var gas = (PictureBox)Field("curveGBox").GetValue(form);
            var gasTile = ((Button[])Field("curveGBtns").GetValue(form))[4];
            int brakeInvalidated = 0, gasInvalidated = 0, gasTileInvalidated = 0;
            int formPaint = 0, formLayout = 0, gasPanelPaint = 0;
            brake.Invalidated += (s, e) => brakeInvalidated++;
            gas.Invalidated += (s, e) => gasInvalidated++;
            gasTile.Invalidated += (s, e) => gasTileInvalidated++;
            form.Paint += (s, e) => formPaint++;
            form.Layout += (s, e) => formLayout++;
            gas.Parent.Parent.Paint += (s, e) => gasPanelPaint++;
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
            Check(gasInvalidated == 0 && gasTileInvalidated == 0 && formPaint == 0 && formLayout == 0,
                "Brake drag repainted the other pedal or rearranged the form");
            Call(form, "OnCurveMouseUp", down, false);
            Check(commands.Count == 1 && commands[0].StartsWith("SETCUSTOM B "), "Release must submit one brake command");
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
        using (var form = new MainForm())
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
                    FeedAxisFrame(form, session, highBrake ? 1023 : 0, highBrake ? 0 : 1023);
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

                FeedAxisFrame(form, session, 4, 1019); // Both still round to the same displayed percentage.
                brake.Update();
                gas.Update();
                Check(brakeInvalidations == frames && gasInvalidations == frames &&
                    brakeMessages.Paints == frames && gasMessages.Paints == frames,
                    "Raw AXIS changes repainted an unchanged displayed percentage");
                FeedAxisFrame(form, session, 512, 1019);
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
        using (var form = new MainForm())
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
        using (var form = new MainForm())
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
            foreach (var size in new[] { new Size(800, 620), new Size(1220, 850) })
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
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "# selected=Original\nOriginal|" + Points + "\nOther|" + Linear + "\n");
        try
        {
            using (var form = new MainForm())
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
                ((Button)Field("cal0B").GetValue(form)).PerformClick();
                Check(commands.Count == 1 && commands[0] == "CAL0 B" && toggles == 0,
                    "A command changed visible availability");
                ((Button[])Field("curveGBtns").GetValue(form))[1].PerformClick();
                ((Button)Field("cal0G").GetValue(form)).PerformClick();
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
                ((Button)Field("cal0G").GetValue(form)).PerformClick();
                Check(commands.Count == 3 && commands[2] == "CAL0 T", "Editing did not resume");
                Call(form, "Disconnect");
                Check(!((Button)Field("cal0B").GetValue(form)).Enabled && !preset.Enabled,
                    "Controls must still disable when disconnected");
            }
        }
        finally { File.Delete(path); }
    }

    static void TestScaledLayout()
    {
        // Exercise WinForms layout scaling without changing the user's Windows DPI setting.
        foreach (float scale in new[] { 1.25f, 1.5f, 1.75f, 2f })
        {
            using (var form = new MainForm())
            {
                ShowTestForm(form);
                form.Scale(new SizeF(scale, scale));
                form.Size = new Size(Math.Max(form.MinimumSize.Width, (int)(835 * scale)), 980);
                form.PerformLayout();
                var graph = (PictureBox)Field("curveGBox").GetValue(form);
                var viewport = (Panel)graph.Parent.Parent.Parent.Parent;
                var reset = (Button)Field("resetBtn").GetValue(form);
                var status = (Label)Field("statusLbl").GetValue(form);
                var about = ButtonText(form, "О программе");
                Check(!viewport.HorizontalScroll.Visible && graph.Bounds.Width > 100 &&
                    graph.Parent.ClientRectangle.Contains(graph.Bounds) && reset.Parent.ClientRectangle.Contains(reset.Bounds) &&
                    status.Width > 100 && about.Parent.ClientRectangle.Contains(about.Bounds),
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
        using (var form = new MainForm())
        using (var port = new SerialPort("COM3"))
        {
            ShowTestForm(form);
            var commands = new List<string>();
            object session = FakeConnection(form, port, "Refreshing", commands.Add);
            Call(form, "HandleLine", session, Settings(Points, Points, 4, 0));
            Call(form, "UpdateTelemetryUI");
            Check(((Label)Field("axisBLabel").GetValue(form)).Text == "13%" &&
                BarValue(form, "axisBBar") == 128 &&
                BarValue(form, "rawBBar") == 0 &&
                ((Label)Field("firmwareLbl").GetValue(form)).Text == "Прошивка: v1.1", "Incorrect idle telemetry");
            Call(form, "HandleLine", session, "STREAM rawB=4500 axB=900 rawT=2060 axT=1023 validB=1 validT=1 zB=-500 zT=60");
            Call(form, "UpdateTelemetryUI");
            Check(((Label)Field("axisGLabel").GetValue(form)).Text == "100%" &&
                BarValue(form, "rawBBar") == 512, "RAW and AXIS must use independent values");

            string[] fields = { "cal0B", "calMaxB", "cal0G", "calMaxG" };
            string[] expected = { "CAL0 B", "CALMAX B", "CAL0 T", "CALMAX T" };
            for (int i = 0; i < fields.Length; i++)
            {
                commands.Clear();
                ((Button)Field(fields[i]).GetValue(form)).PerformClick();
                Call(form, "HandleLine", session, i == 0 ? "ERR no signal" : "OK");
                Check(commands.Count == 2 && commands[0] == expected[i] && commands[1] == "GET", "Incorrect calibration binding");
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
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string brakePath = path + "-brake.txt", throttlePath = path + "-throttle.txt";
        var name = (Func<string, string>)(_ => "# Example");
        try
        {
            using (var form = new MainForm())
            using (var port = new SerialPort("COM3"))
            {
                var brake = UsePresetFile(form, false, brakePath);
                var throttle = UsePresetFile(form, true, throttlePath);
                var commands = new List<string>();
                object session = FakeConnection(form, port, "Refreshing", commands.Add);
                Call(form, "HandleLine", session, Settings(Points, Linear, 4, 0));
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
                Call(form, "HandleLine", session, "OK");
                Check(commands.Count == 3 && commands[0] == "SETCUSTOM T " + Linear &&
                    commands[1] == "SET curveT=4" && commands[2] == "GET", "Preset did not apply to the selected pedal");
                Call(form, "HandleLine", session, Settings(Points, Linear));
                ((int[])Field("customG").GetValue(form))[0] = 100;
                var before = File.ReadAllBytes(throttlePath);
                Call(form, "SaveCurrentAsPreset", true, name, (Func<string, bool>)(_ => false));
                Check(Convert.ToBase64String(before) == Convert.ToBase64String(File.ReadAllBytes(throttlePath)) &&
                    throttle.SelectedIndex == 1 && ((int[])Field("customG").GetValue(form))[0] == 100 &&
                    commands.Count == 3, "Cancel modified the file, selection, active curve, or command log");
                throttle.SelectedIndex = 0;
                Call(form, "SaveCurrentAsPreset", true, (Func<string, string>)(_ => " # eXAMPLE "),
                    (Func<string, bool>)(existing => existing == "# Example"));
                Check(File.ReadAllText(throttlePath).Contains("# Example|100,") &&
                    File.ReadAllText(brakePath).Contains("# Example|" + Points) && commands.Count == 3,
                    "Overwriting a throttle preset changed brake or sent commands");
            }
            using (var restarted = new MainForm())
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

    static void TestFreshPresets()
    {
        string legacy = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "curves-v2.txt");
        string before = File.ReadAllText(legacy);
        Check(before.Contains("|"), "Fresh-preset probe requires a legacy fixture beside the test executable");
        using (var form = new MainForm())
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
        }
        Console.WriteLine("First startup: independent empty lists; legacy fixture and active curves preserved.");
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
            Call(form, "HandleLine", session, "DATA ver=1.1 zB=" + zeroB + " sB=1500000 dB=0 cB=0 rawB=0 axB=0 validB=1" +
                " zT=" + zeroT + " sT=450000 dT=0 cT=0 rawT=0 axT=0 validT=1 customB=" + points + " customT=" + points);
            Check((int)Field("zeroB").GetValue(form) == (format ? 0 : -500) &&
                (int)Field("spanB").GetValue(form) == 1500000 &&
                ((int[])Field("customB").GetValue(form))[0] == (format ? 0 : 128) &&
                ((ComboBox)Field("curveGCombo").GetValue(form)).SelectedIndex == 0, "Reset result was not applied from GET");
        }
        commands.Clear();
    }

    static void TestResetCommands()
    {
        using (var form = new MainForm())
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

    static void VisitDialog(Action open, string title, Action<Form> inspect)
    {
        Exception failure = null;
        bool visited = false;
        var waiting = Stopwatch.StartNew();
        using (var timer = new System.Windows.Forms.Timer { Interval = 100 })
        {
            timer.Tick += (s, e) =>
            {
                foreach (Form dialog in Application.OpenForms)
                {
                    if (!dialog.Visible || dialog.Text != title) continue;
                    timer.Stop();
                    visited = true;
                    try { inspect(dialog); }
                    catch (Exception ex) { failure = ex; }
                    finally { if (dialog.DialogResult == DialogResult.None) dialog.DialogResult = DialogResult.Cancel; }
                    return;
                }
                if (waiting.ElapsedMilliseconds < 2000) return;
                timer.Stop();
                foreach (Form dialog in Application.OpenForms)
                    if (dialog.Modal) dialog.DialogResult = DialogResult.Cancel;
            };
            timer.Start();
            open();
        }
        if (failure != null) throw new Exception("Dialog check failed: " + title, failure);
        Check(visited, "Dialog was not shown: " + title);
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
                Point top = graph.PointToScreen(Point.Empty);
                int x = top.X - form.Left + 3, y = top.Y - form.Top;
                Color above = image.GetPixel(x, y - 2), inside = image.GetPixel(x, y + 2);
                Check(Math.Abs(above.R - inside.R) + Math.Abs(above.G - inside.G) + Math.Abs(above.B - inside.B) < 14,
                    "The graph cut off the stripe glow: " + field + " (" + above + " → " + inside + ")");
            }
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
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using (var form = new MainForm())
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
        using (var form = new MainForm())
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
            var previousSize = form.Size;
            form.Size = new Size(800, 620);
            var viewport = (Panel)graph.Parent.Parent.Parent.Parent;
            Check(viewport.VerticalScroll.Visible && !viewport.HorizontalScroll.Visible, "Compact layout must only scroll vertically: " +
                viewport.Size + " client " + viewport.ClientSize + " display " + viewport.DisplayRectangle +
                " pedals " + graph.Parent.Parent.Parent.Bounds + " V=" + viewport.VerticalScroll.Visible +
                " H=" + viewport.HorizontalScroll.Visible);
            Capture(form, screenshots, "main-compact.png");
            viewport.AutoScrollPosition = new Point(0, viewport.DisplayRectangle.Height);
            var curveReset = (Button)Field("resetCurveGBtn").GetValue(form);
            Check(viewport.RectangleToScreen(viewport.ClientRectangle).Contains(curveReset.RectangleToScreen(curveReset.ClientRectangle)),
                "Scrolling could not reveal the lower pedal controls");
            Capture(form, screenshots, "main-compact-scroll.png");
            viewport.AutoScrollPosition = Point.Empty;
            form.Size = previousSize;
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
                foreach (string required in new[] { "RACING PEDALS", "Версия " + MainForm.AppVersion, "STM32F103 Blue Pill", "1.1",
                    "Racing Pedals 1.1", "USB Virtual COM", "Developed by", " Sava",
                    "Создано симрейсером для симрейсеров.", "© 2026 Racing Pedals" })
                    Check(labels.Contains(required), "About is missing " + required);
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
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, "# selected=Original\nOriginal|" + Points + "\nOther|" + Linear + "\n");
        try
        {
            using (var form = new MainForm())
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
                Check(!combo.DroppedDown && combo.SelectedIndex == 1 && commands.Count == 0 && changes == 0,
                    "Dismissal did not preserve the selection: open=" + combo.DroppedDown +
                    ", selection=" + combo.SelectedIndex + ", changes=" + changes + ", commands=" + string.Join(",", commands));
                combo.Select();
                combo.DroppedDown = true;
                ComboKey(combo, Keys.Down);
                ComboKey(combo, Keys.Enter);
                Check(!combo.DroppedDown && combo.SelectedIndex == 2 && changes == 1 &&
                    commands.SequenceEqual(new[] { "SETCUSTOM B " + Linear }),
                    "An explicit keyboard selection did not apply the preset exactly once");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Linear, Linear));
                commands.Clear();
                combo.DroppedDown = true;
                IntPtr list = ComboList(combo);
                var row = new IntPtr(((combo.ItemHeight + combo.ItemHeight / 2) << 16) | 12);
                SendMessage(list, 0x0200, IntPtr.Zero, row);
                Check(commands.Count == 0 && changes == 1, "Hover must not apply a preset");
                SendMessage(list, 0x0201, new IntPtr(1), row);
                SendMessage(list, 0x0202, IntPtr.Zero, row);
                Application.DoEvents();
                Check(!combo.DroppedDown && combo.SelectedIndex == 1 && changes == 2 &&
                    commands.SequenceEqual(new[] { "SETCUSTOM B " + Points }),
                    "A mouse selection did not apply the preset exactly once");
                Call(form, "HandleLine", session, "OK");
                Call(form, "HandleLine", session, Settings(Points, Linear));
                commands.Clear();
                for (int i = 1; i <= 20; ++i) combo.Items.Add("Test preset " + i);
                combo.Focus();
                combo.DroppedDown = true;
                ComboKey(combo, Keys.End);
                Check(combo.DroppedDown && changes == 2 && commands.Count == 0,
                    "Browsing a long list committed a preset or closed the list");
                CapturePopup(ComboList(combo), screenshots, "preset-list-long.png");
                ComboKey(combo, Keys.Escape);
                Check(combo.SelectedIndex == 1 && commands.Count == 0, "A long-list cancellation applied a preset");
            }
        }
        finally
        {
            File.Delete(path);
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

    [STAThread]
    public static void Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        TestPointsAndGeometry();
        TestDeviceAndDrag();
        TestResetCurves();
        TestReconnectAndLayout();
        TestPaintScope();
        TestAxisPercentPainting();
        TestButtonPainting();
        TestCommandHeader();
        TestBusyControls();
        TestScaledLayout();
        TestDeviceBindings();
        TestPresetRoundTrip();
        string screenshots = args.Length == 2 && args[0] == "--screens" ? args[1] : null;
        TestPresetDropDown(screenshots);
        TestPresetDialogs(screenshots);
        TestResetCommands();
        TestModalWindows(screenshots);
        Console.WriteLine("WinForms: telemetry, calibration, all curves, presets, mock resets, modal dialogs, layout and 20 simulated reconnect cycles passed.");
        if (args.Length == 1 && args[0] == "--fresh-presets") TestFreshPresets();
        else if (args.Length == 1) TestLegacyPort(args[0]);
        if (args.Length == 2 && args[0] == "--live") TestLiveReconnect(args[1]);
    }
}
