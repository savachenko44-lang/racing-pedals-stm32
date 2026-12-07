using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public partial class MainForm
{
    internal enum ButtonGlyph { None, Settings, Info, Warning, Reset, Save, Crosshair, Gauge, Link, Pedal, Trash,
        Minimize, Maximize, Restore, Close }

    static void DrawButtonCaption(Graphics g, Rectangle bounds, string text, Font font, Color color, ButtonGlyph glyph)
    {
        TextFormatFlags flags = TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        if (glyph != ButtonGlyph.None)
        {
            int mark = Pixels(g.DpiX, 16);
            if (text.Length == 0)
            {
                DrawButtonGlyph(g, bounds.Left + (bounds.Width - mark) / 2,
                    bounds.Top + (bounds.Height - mark) / 2, mark, color, glyph);
                return;
            }
            int textWidth = TextRenderer.MeasureText(g, text, font, new Size(32767, bounds.Height),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
            int gap = Pixels(g.DpiX, 6);
            if (textWidth + mark + 2 * gap <= bounds.Width)
            {
                int placement = bounds.Left + (bounds.Width - textWidth - mark - gap) / 2;
                DrawButtonGlyph(g, placement, bounds.Top + (bounds.Height - mark) / 2, mark, color, glyph);
                int textLeft = placement + mark + gap;
                bounds = Rectangle.FromLTRB(textLeft, bounds.Top, bounds.Right - 2, bounds.Bottom);
                TextRenderer.DrawText(g, text, font, bounds, color, flags);
                return;
            }
        }
        TextRenderer.DrawText(g, text, font, bounds, color, flags | TextFormatFlags.HorizontalCenter);
    }

    static void DrawButtonGlyph(Graphics g, int x, int y, int size, Color color, ButtonGlyph glyph)
    {
        var state = g.Save();
        g.TranslateTransform(x, y);
        g.ScaleTransform(size / 16f, size / 16f);
        using (var pen = new Pen(color, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            switch (glyph)
            {
                case ButtonGlyph.Info:
                    g.DrawEllipse(pen, 1, 1, 14, 14);
                    g.DrawLine(pen, 8, 7, 8, 11);
                    g.DrawLine(pen, 8, 4.5f, 8, 4.7f);
                    break;
                case ButtonGlyph.Warning:
                    pen.LineJoin = LineJoin.Round;
                    g.DrawPolygon(pen, new[] { new PointF(8, 1.5f), new PointF(15, 14), new PointF(1, 14) });
                    g.DrawLine(pen, 8, 5.5f, 8, 9);
                    g.DrawLine(pen, 8, 11.3f, 8, 11.5f);
                    break;
                case ButtonGlyph.Settings:
                    g.DrawPolygon(pen, new[] { new PointF(6, 1), new PointF(10, 1), new PointF(11, 4),
                        new PointF(14, 4), new PointF(15, 8), new PointF(13, 10), new PointF(13, 13),
                        new PointF(9, 15), new PointF(7, 14), new PointF(3, 13), new PointF(3, 10),
                        new PointF(1, 8), new PointF(2, 4), new PointF(5, 4) });
                    g.DrawEllipse(pen, 5.5f, 5.5f, 5, 5);
                    break;
                case ButtonGlyph.Reset:
                    g.DrawArc(pen, 2, 2, 12, 12, 15, 302);
                    g.DrawLines(pen, new[] { new PointF(13, 1), new PointF(13.5f, 5), new PointF(9.5f, 5) });
                    break;
                case ButtonGlyph.Save:
                    pen.LineJoin = LineJoin.Round;
                    g.DrawPolygon(pen, new[] { new PointF(2, 1), new PointF(11, 1), new PointF(14, 4),
                        new PointF(14, 15), new PointF(2, 15) });
                    g.DrawRectangle(pen, 5, 1, 5, 5);
                    g.DrawRectangle(pen, 5, 9, 6, 6);
                    break;
                case ButtonGlyph.Trash:
                    pen.LineJoin = LineJoin.Round;
                    g.DrawLine(pen, 1.5f, 4, 14.5f, 4);
                    g.DrawLines(pen, new[] { new PointF(5.5f, 4), new PointF(6, 1.5f),
                        new PointF(10, 1.5f), new PointF(10.5f, 4) });
                    g.DrawLines(pen, new[] { new PointF(3, 4), new PointF(4, 14.5f),
                        new PointF(12, 14.5f), new PointF(13, 4) });
                    g.DrawLine(pen, 6.5f, 7, 6.5f, 11.5f);
                    g.DrawLine(pen, 9.5f, 7, 9.5f, 11.5f);
                    break;
                case ButtonGlyph.Minimize:
                    g.DrawLine(pen, 3, 10, 13, 10);
                    break;
                case ButtonGlyph.Maximize:
                    g.DrawRectangle(pen, 3, 3, 10, 10);
                    break;
                case ButtonGlyph.Restore:
                    g.DrawLines(pen, new[] { new PointF(5, 5), new PointF(5, 2),
                        new PointF(14, 2), new PointF(14, 11), new PointF(11, 11) });
                    g.DrawRectangle(pen, 2, 5, 9, 9);
                    break;
                case ButtonGlyph.Close:
                    g.DrawLine(pen, 3, 3, 13, 13);
                    g.DrawLine(pen, 3, 13, 13, 3);
                    break;
                case ButtonGlyph.Crosshair:
                    g.DrawEllipse(pen, 3, 3, 10, 10);
                    g.DrawLine(pen, 8, 1, 8, 5);
                    g.DrawLine(pen, 8, 11, 8, 15);
                    g.DrawLine(pen, 1, 8, 5, 8);
                    g.DrawLine(pen, 11, 8, 15, 8);
                    break;
                case ButtonGlyph.Gauge:
                    g.DrawArc(pen, 1, 3, 14, 14, 155, 230);
                    g.DrawLine(pen, 3, 12.5f, 13, 12.5f);
                    g.DrawLine(pen, 8, 10, 11, 6.5f);
                    g.DrawLine(pen, 8, 4.5f, 8, 5.5f);
                    break;
                case ButtonGlyph.Link:
                    g.TranslateTransform(8, 8);
                    g.RotateTransform(-44);
                    using (var left = RoundedRect(new Rectangle(-8, -2, 7, 4), 2))
                    using (var right = RoundedRect(new Rectangle(1, -2, 7, 4), 2))
                    {
                        g.DrawPath(pen, left);
                        g.DrawPath(pen, right);
                        g.DrawLine(pen, -2, 0, 2, 0);
                    }
                    break;
                case ButtonGlyph.Pedal:
                    pen.LineJoin = LineJoin.Round;
                    g.DrawPolygon(pen, new[] { new PointF(8, 1), new PointF(15, 1), new PointF(11, 10), new PointF(4, 10) });
                    g.DrawLine(pen, 6, 11, 4, 14.5f);
                    g.DrawLine(pen, 4, 14.5f, 10, 14.5f);
                    using (var dot = new SolidBrush(color))
                        foreach (var point in new[] { new PointF(9, 3.5f), new PointF(12, 3.5f),
                            new PointF(7.5f, 7.5f), new PointF(10.5f, 7.5f) })
                            FillDot(g, dot, point, .7f);
                    break;
            }
        }
        g.Restore(state);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    const int WmNcCalcSize = 0x0083;
    const int WmNcHitTest = 0x0084;
    const int WmNcActivate = 0x0086;
    const int WmWindowPosChanged = 0x0047;
    const int WmSysCommand = 0x0112;
    const int ScMinimize = 0xF020, ScMaximize = 0xF030, ScRestore = 0xF120;
    const int CaptionHeight = 32;
    Size normalWindowSize;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX
            parameters.Style |= 0x00040000 | 0x00080000 | 0x00020000 | 0x00010000;
            return parameters;
        }
    }

    sealed class WindowCaption : Panel
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcHitTest)
                m.Result = new IntPtr(-1); // HTTRANSPARENT: let the form handle dragging.
            else
                base.WndProc(ref m);
        }
    }

    Panel BuildWindowCaption()
    {
        var caption = new WindowCaption { Dock = DockStyle.Top, Height = CaptionHeight, BackColor = Bg };
        caption.Paint += (s, e) =>
        {
            int mark = Pixels(e.Graphics.DpiX, 18), x = Pixels(e.Graphics.DpiX, 12);
            if (headerImage != null)
            {
                e.Graphics.DrawImage(headerImage, x, (caption.Height - mark) / 2, mark, mark);
                x += mark + Pixels(e.Graphics.DpiX, 7);
            }
            TextRenderer.DrawText(e.Graphics, Text, caption.Font,
                new Rectangle(x, 0, caption.Width - x, caption.Height), Fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 117, WrapContents = false,
            BackColor = Color.Transparent, Padding = new Padding(0, 3, 5, 0) };
        caption.Controls.Add(buttons);
        var minimize = CaptionButton(ButtonGlyph.Minimize, "Свернуть");
        var maximize = CaptionButton(ButtonGlyph.Maximize, "Развернуть");
        var close = CaptionButton(ButtonGlyph.Close, "Закрыть");
        // Defer the system command: sending WM_SYSCOMMAND re-entrantly from the
        // Click handler (inside WM_LBUTTONUP dispatch) is discarded by the
        // system, so real mouse clicks did nothing while PerformClick() worked.
        minimize.Click += (s, e) => BeginInvoke((Action)(() =>
            SendMessage(Handle, WmSysCommand, new IntPtr(ScMinimize), IntPtr.Zero)));
        maximize.Click += (s, e) => BeginInvoke((Action)(() => SendMessage(Handle, WmSysCommand,
            new IntPtr(WindowState == FormWindowState.Maximized ? ScRestore : ScMaximize), IntPtr.Zero)));
        close.Click += (s, e) => Close();
        Resize += (s, e) =>
        {
            var glyph = WindowState == FormWindowState.Maximized ? ButtonGlyph.Restore : ButtonGlyph.Maximize;
            if (maximize.Glyph == glyph) return;
            maximize.Glyph = glyph;
            maximize.AccessibleName = glyph == ButtonGlyph.Restore ? "Восстановить размер" : "Развернуть";
            maximize.Invalidate();
        };
        buttons.Controls.AddRange(new Control[] { minimize, maximize, close });
        return caption;
    }

    static RaceButton CaptionButton(ButtonGlyph glyph, string name)
    {
        return new RaceButton(false)
        {
            Glyph = glyph, AccessibleName = name, Size = new Size(36, 27),
            Margin = new Padding(0, 0, 1, 0), TabStop = false
        };
    }

    bool HandleMainWindowFrame(ref Message m)
    {
        if (m.Msg == WmNcActivate && !IsIconic(m.HWnd))
        {
            // Keep normal activation, but do not repaint the native sizing
            // frame over the client area that already draws our caption.
            m.LParam = new IntPtr(-1);
            base.WndProc(ref m);
            return true;
        }
        if (m.Msg == WmSysCommand)
        {
            int command = (int)(m.WParam.ToInt64() & 0xfff0);
            if (WindowState == FormWindowState.Normal && (command == ScMinimize || command == ScMaximize))
                normalWindowSize = Size;
            if (command == ScRestore && !normalWindowSize.IsEmpty)
            {
                Size restored = normalWindowSize;
                base.WndProc(ref m);
                if (WindowState == FormWindowState.Normal)
                {
                    normalWindowSize = Size.Empty;
                    if (Size != restored) Size = restored;
                }
                return true;
            }
        }
        if (m.Msg == WmWindowPosChanged)
        {
            FormWindowState previous = WindowState;
            if (normalWindowSize.IsEmpty && previous == FormWindowState.Normal && (IsZoomed(m.HWnd) || IsIconic(m.HWnd)))
                normalWindowSize = Size;
            base.WndProc(ref m);
            if (previous != FormWindowState.Normal && WindowState == FormWindowState.Normal && !normalWindowSize.IsEmpty)
            {
                Size restored = normalWindowSize;
                normalWindowSize = Size.Empty;
                // Apply after WinForms has finished restoring the saved bounds;
                // it can otherwise add the invisible native frame a second time.
                BeginInvoke((Action)(() =>
                {
                    if (WindowState == FormWindowState.Normal && Size != restored)
                        Size = restored;
                }));
            }
            return true;
        }
        // Keep the native resizable-window style and system menu, but allocate
        // the visible title area to our client controls.
        if (m.Msg == WmNcCalcSize && m.LParam != IntPtr.Zero)
        {
            if (IsZoomed(m.HWnd))
            {
                var proposed = Rectangle.FromLTRB(Marshal.ReadInt32(m.LParam, 0), Marshal.ReadInt32(m.LParam, 4),
                    Marshal.ReadInt32(m.LParam, 8), Marshal.ReadInt32(m.LParam, 12));
                var visible = Rectangle.Intersect(proposed, Screen.FromRectangle(proposed).WorkingArea);
                if (!visible.IsEmpty)
                {
                    Marshal.WriteInt32(m.LParam, 0, visible.Left);
                    Marshal.WriteInt32(m.LParam, 4, visible.Top);
                    Marshal.WriteInt32(m.LParam, 8, visible.Right);
                    Marshal.WriteInt32(m.LParam, 12, visible.Bottom);
                }
            }
            m.Result = IntPtr.Zero;
            return true;
        }
        if (m.Msg != WmNcHitTest) return false;
        int coordinates = unchecked((int)m.LParam.ToInt64());
        Point point = PointToClient(new Point((short)coordinates, (short)(coordinates >> 16)));
        if (!ClientRectangle.Contains(point)) return false;
        int edge = Pixels(GraphDpi, 5);
        if (WindowState == FormWindowState.Normal)
        {
            bool left = point.X < edge, right = point.X >= ClientSize.Width - edge;
            if (point.Y < edge) { m.Result = new IntPtr(left ? 13 : right ? 14 : 12); return true; }
            if (point.Y >= ClientSize.Height - edge) { m.Result = new IntPtr(left ? 16 : right ? 17 : 15); return true; }
            if (left || right) { m.Result = new IntPtr(left ? 10 : 11); return true; }
        }
        m.Result = new IntPtr(point.Y < Pixels(GraphDpi, CaptionHeight) ? 2 : 1); // HTCAPTION / HTCLIENT.
        return true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (HC) return;
        int enabled = 1;
        try
        {
            if (DwmSetWindowAttribute(Handle, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref enabled, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        int captionColor = 0x2B2B2B; // COLORREF: dark grey.
        try { DwmSetWindowAttribute(Handle, 35, ref captionColor, sizeof(int)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        int borderColor = 0x2B2B2B;
        try { DwmSetWindowAttribute(Handle, 34, ref borderColor, sizeof(int)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    static int Pixels(float dpi, int logical)
    {
        return Math.Max(1, (int)Math.Round(logical * dpi / 96f));
    }

    static void PaintSurface(Graphics g, Rectangle bounds)
    {
        if (bounds.Width < 3 || bounds.Height < 3) return;
        bounds.Width--;
        bounds.Height--;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = RoundedRect(bounds, Pixels(g.DpiX, 14)))
        using (var surface = new LinearGradientBrush(bounds, PanelBg, HC ? PanelBg : Bg, 82f))
        using (var border = new Pen(Border))
        {
            g.FillPath(surface, path);
            g.DrawPath(border, path);
        }
    }

    static readonly Color PedalSurface = Color.FromArgb(7, 15, 20);

    static float SmoothCoverage(float value)
    {
        float t = Math.Max(0f, Math.Min(1f, value));
        return t * t * (3f - 2f * t);
    }

    static Color MixColor(Color surface, Color light, float amount)
    {
        return Color.FromArgb(
            surface.R + (int)Math.Round((light.R - surface.R) * amount),
            surface.G + (int)Math.Round((light.G - surface.G) * amount),
            surface.B + (int)Math.Round((light.B - surface.B) * amount));
    }

    static Bitmap CreatePedalBackground(Size size, float dpi, Color accent, Color surround, bool highContrast)
    {
        Color surface = highContrast ? SystemColors.Control : PedalSurface;
        Color border = highContrast ? SystemColors.ControlText : Border;
        if (highContrast) surround = SystemColors.Window;
        float scale = dpi / 96f;
        float halfWidth = size.Width / 2f, halfHeight = size.Height / 2f;
        float inset = Math.Min(8f * scale, Math.Min(halfWidth, halfHeight) / 2f);
        float radius = Math.Min(18f * scale, Math.Min(halfWidth, halfHeight) - inset);
        float branchLength = Math.Min(halfWidth * 1.2f, 270f * scale);
        int[] pixels = new int[size.Width * size.Height];
        var leftWeights = new float[size.Width];
        var branchWeights = new float[size.Width];
        for (int x = 0; x < size.Width; x++)
        {
            leftWeights[x] = SmoothCoverage(1f - (x + .5f - inset) / (42f * scale));
            branchWeights[x] = SmoothCoverage(1f - (x + .5f - inset) / branchLength);
        }

        // One signed distance field follows the straight edges and the rounded
        // corners. Compose the halo, face and fine border onto the window color
        // before drawing any child controls.
        for (int y = 0; y < size.Height; y++)
        {
            float edgeY = Math.Min(y + .5f, size.Height - y - .5f);
            float cornerY = inset + radius - edgeY;
            float branch = SmoothCoverage(1f - (edgeY - inset) / (28f * scale));
            float rimStrength = .55f + .37f * SmoothCoverage(1f - edgeY / (halfHeight * .66f));
            float depth = y / (float)size.Height;
            Color face = highContrast ? surface : MixColor(surface, PanelBg,
                .42f * SmoothCoverage(1f - depth * 3.5f) + .12f * SmoothCoverage((depth - .64f) * 2.8f));
            int offset = y * size.Width;
            for (int x = 0; x < size.Width; x++)
            {
                float cornerX = Math.Abs(x + .5f - halfWidth) - halfWidth + inset + radius;
                float distance = Math.Max(cornerX, cornerY) - radius;
                if (cornerX > 0f && cornerY > 0f)
                    distance = (float)Math.Sqrt(cornerX * cornerX + cornerY * cornerY) - radius;

                Color pixel = distance < -.5f ? face : MixColor(surround, face, SmoothCoverage(.5f - distance));
                float outline = SmoothCoverage(1.3f - Math.Abs(distance) / scale);
                if (outline > 0f)
                    pixel = MixColor(pixel, border, outline * .75f);
                if (!highContrast && !accent.IsEmpty && x + .5f < inset + branchLength)
                {
                    float left = leftWeights[x];
                    float aroundCorner = left * rimStrength + (1f - left) * branch * branchWeights[x] * .52f;
                    float falloff = distance < 0f ? 18f * scale : inset;
                    float glow = aroundCorner * SmoothCoverage(1f - Math.Abs(distance) / falloff);
                    if (glow > 0f) pixel = MixColor(pixel, accent, glow);
                }
                pixels[offset + x] = pixel.ToArgb();
            }
        }

        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        try
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                for (int y = 0; y < size.Height; y++)
                    Marshal.Copy(pixels, y * size.Width, IntPtr.Add(data.Scan0, y * data.Stride), size.Width);
            }
            finally { bitmap.UnlockBits(data); }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    static float Scaled(float dpi, float logical)
    {
        return logical * dpi / 96f;
    }

    static Color RedShade(int intensity)
    {
        return Color.FromArgb(intensity, 0, 0);
    }

    sealed class AxisPercentLabel : Label
    {
        string caption;

        public AxisPercentLabel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer, true);
        }

        // A native STATIC redraws synchronously on WM_SETTEXT, before Label's buffered paint.
        // Keep the caption in managed state so the parent background and digits paint together.
        // The fixed-size title cell only needs a repaint, not Label's text/layout processing.
        public override string Text
        {
            get { return caption ?? string.Empty; }
            set
            {
                string next = value ?? string.Empty;
                if (Text == next) return;
                caption = next;
                Invalidate();
            }
        }
    }

    sealed class LinkStatusLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int pad = Pixels(g.DpiX, 9);
            int mark = Pixels(g.DpiX, 13);
            int width = Math.Min(Width - 2, TextRenderer.MeasureText(g, Text, Font).Width + 3 * pad + mark);
            int height = Math.Min(Height - 2, Font.Height + Pixels(g.DpiY, 5));
            if (width <= 3 * pad + mark || height < 4) return;
            var badge = new Rectangle(Width - width - 1, (Height - height) / 2, width, height);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundedRect(badge, height / 2))
            using (var button = new SolidBrush(HC ? SystemColors.Window : GraphBg))
            using (var border = new Pen(Border))
            using (var marker = new SolidBrush(ForeColor))
            {
                g.FillPath(button, path);
                g.DrawPath(border, path);
                if (ForeColor == Success)
                    DrawButtonGlyph(g, badge.Left + pad, badge.Top + (height - mark) / 2, mark, ForeColor, ButtonGlyph.Link);
                else
                    FillDot(g, marker, new PointF(badge.Left + pad + mark / 2f, badge.Top + height / 2f),
                        Scaled(g.DpiX, 3.5f));
            }
            var text = Rectangle.FromLTRB(badge.Left + 2 * pad + mark, badge.Top, badge.Right - pad, badge.Bottom);
            TextRenderer.DrawText(g, Text, Font, text, ForeColor,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    static Label MakeFooterLabel(string text)
    {
        return new Label { Text = text, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft,
            Anchor = AnchorStyles.Left, ForeColor = Fg, BackColor = Color.Transparent, Margin = Padding.Empty };
    }

    static Control MakeFooterDivider()
    {
        return new Panel { Size = new Size(1, 21), Anchor = AnchorStyles.None, BackColor = Fg,
            Margin = new Padding(10, 0, 10, 0) };
    }

    sealed class ConnectionCheck : Control
    {
        bool confirmed;

        public ConnectionCheck()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "Подключение контроллера не подтверждено";
        }

        public bool Confirmed
        {
            get { return confirmed; }
            set
            {
                if (confirmed == value) return;
                confirmed = value;
                AccessibleName = value ? "Подключение контроллера подтверждено" : "Подключение контроллера не подтверждено";
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!confirmed) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float diameter = Math.Min(Width, Height) - 2;
            if (diameter < 1) return;
            using (var brush = new SolidBrush(Success))
            using (var pen = new Pen(HC ? SystemColors.HighlightText : Bg, Scaled(g.DpiX, 2.1f))
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.FillEllipse(brush, 1, 1, diameter, diameter);
                g.DrawLines(pen, new[] { new PointF(diameter * .24f + 1, diameter * .50f + 1),
                    new PointF(diameter * .42f + 1, diameter * .66f + 1),
                    new PointF(diameter * .75f + 1, diameter * .33f + 1) });
            }
        }
    }

    sealed class RaceComboBox : ComboBox
    {
        const int WmPaint = 0x000F;
        const int WmEraseBackground = 0x0014;
        const int WmPrint = 0x0317;
        const int WmPrintClient = 0x0318;
        const int WmCommandReflect = 0x2111;
        const int SelectionAccepted = 9;
        const int SelectionCanceled = 10;

        bool hover, choosing, accepted;
        int openingIndex;

        public int CommittedIndex { get { return choosing ? openingIndex : SelectedIndex; } }
        public bool PresetField { get; set; }

        public RaceComboBox()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            BackColor = HC ? SystemColors.Window : GraphBg;
            ForeColor = Fg;
            FlatStyle = FlatStyle.Flat;
            if (!HC) DrawMode = DrawMode.OwnerDrawFixed;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (!HC && !PresetField) ItemHeight = Font.Height + Pixels(GraphDpi, 8);
        }

        public void FitPresetField(int targetHeight)
        {
            if (HC) return;
            int height = targetHeight - 2 * SystemInformation.FixedFrameBorderSize.Height;
            if (height > 0 && ItemHeight != height) ItemHeight = height;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (HC) return;
            var info = new ComboWindowInfo { Size = Marshal.SizeOf(typeof(ComboWindowInfo)) };
            if (GetComboBoxInfo(Handle, ref info) && info.List != IntPtr.Zero)
                SetWindowTheme(info.List, "DarkMode_Explorer", null);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hover = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = false;
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            if (!Enabled) CancelPopup();
            Invalidate();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            choosing = false;
            base.OnHandleDestroyed(e);
        }

        protected override void OnDropDown(EventArgs e)
        {
            choosing = true;
            accepted = false;
            openingIndex = SelectedIndex;
            base.OnDropDown(e);
            Invalidate();
        }

        protected override void OnDropDownClosed(EventArgs e)
        {
            // The native control can send its final selection notification after CLOSEUP.
            if (IsHandleCreated) BeginInvoke((Action)FinishSelection);
            base.OnDropDownClosed(e);
            Invalidate();
        }

        void FinishSelection()
        {
            if (!choosing || DroppedDown) return;
            if (!accepted && openingIndex < Items.Count && SelectedIndex != openingIndex)
                SelectedIndex = openingIndex;
            bool changed = accepted && SelectedIndex != openingIndex;
            choosing = false;
            if (changed) base.OnSelectedIndexChanged(EventArgs.Empty);
            Invalidate();
        }

        public void CancelPopup()
        {
            if (!choosing) return;
            if (DroppedDown) DroppedDown = false;
            accepted = false;
            FinishSelection();
        }

        protected override void OnSelectedIndexChanged(EventArgs e)
        {
            if (!choosing) base.OnSelectedIndexChanged(e);
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmCommandReflect && choosing)
            {
                int notification = (int)((m.WParam.ToInt64() >> 16) & 0xffff);
                if (notification == SelectionAccepted) accepted = true;
                if (notification == SelectionCanceled) accepted = false;
            }
            if (!HC && Parent != null && ClientSize.Width > 1 && ClientSize.Height > 1)
            {
                switch (m.Msg)
                {
                    case WmEraseBackground:
                        m.Result = new IntPtr(1);
                        return;
                    case WmPrint:
                    case WmPrintClient:
                        if (m.WParam != IntPtr.Zero)
                        {
                            PaintFrame(m.WParam);
                            return;
                        }
                        break;
                    case WmPaint:
                        if (m.WParam != IntPtr.Zero)
                        {
                            PaintFrame(m.WParam);
                            return;
                        }
                        PaintNativeFrame(m.HWnd);
                        return;
                }
            }
            base.WndProc(ref m);
        }

        void PaintNativeFrame(IntPtr window)
        {
            var paint = new NativePaint();
            IntPtr dc = BeginPaint(window, ref paint);
            try
            {
                if (dc != IntPtr.Zero) PaintFrame(dc);
            }
            finally
            {
                EndPaint(window, ref paint);
            }
        }

        void PaintFrame(IntPtr dc)
        {
            var bounds = ClientRectangle;
            using (var buffer = BufferedGraphicsManager.Current.Allocate(dc, bounds))
            {
                var g = buffer.Graphics;
                var state = g.Save();
                g.TranslateTransform(-Left, -Top);
                using (var parentPaint = new PaintEventArgs(g, Bounds))
                {
                    InvokePaintBackground(Parent, parentPaint);
                    InvokePaint(Parent, parentPaint);
                }
                g.Restore(state);
                int inset = PresetField ? Pixels(GraphDpi, 2) : 1;
                bounds.Inflate(-inset, -inset);
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    buffer.Render(dc);
                    return;
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Color surface = Enabled ? (hover || DroppedDown ? ButtonBg : GraphBg) : Bg;
                using (var path = RoundedRect(bounds, Pixels(GraphDpi, PresetField ? 8 : 6)))
                using (Brush fill = PresetField
                    ? (Brush)new LinearGradientBrush(bounds, Enabled && (hover || DroppedDown)
                        ? ButtonHover : ButtonBg, PedalSurface, 90f)
                    : new SolidBrush(surface))
                using (var border = new Pen(Enabled && Focused ? Fg : Border))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(border, path);
                }
                int arrowWidth = Pixels(GraphDpi, 18);
                int padding = Pixels(GraphDpi, 6);
                int index = CommittedIndex;
                Color textColor = Enabled ? Fg : Muted;
                if (index >= 0 && index < Items.Count && bounds.Width > arrowWidth + padding)
                {
                    var label = Rectangle.FromLTRB(bounds.Left + padding, bounds.Top, bounds.Right - arrowWidth, bounds.Bottom);
                    TextRenderer.DrawText(g, GetItemText(Items[index]), Font, label, textColor,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                }
                if (bounds.Width >= arrowWidth)
                {
                    float x = bounds.Right - arrowWidth / 2f;
                    float y = bounds.Top + bounds.Height / 2f;
                    float half = Scaled(GraphDpi, 4f);
                    float direction = DroppedDown ? -1f : 1f;
                    using (var arrow = new Pen(textColor, Scaled(GraphDpi, 1.65f))
                        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        g.DrawLines(arrow, new[] { new PointF(x - half, y - half * .5f * direction),
                            new PointF(x, y + half * .5f * direction), new PointF(x + half, y - half * .5f * direction) });
                    }
                }
                buffer.Render(dc);
            }
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if ((e.State & DrawItemState.ComboBoxEdit) != 0) return;
            bool highlighted = (e.State & DrawItemState.Selected) != 0;
            bool current = e.Index >= 0 && e.Index == CommittedIndex;
            using (var background = new SolidBrush(highlighted ? ButtonHover : current ? ButtonBg : BackColor))
                e.Graphics.FillRectangle(background, e.Bounds);
            if (e.Index < 0 || e.Index >= Items.Count) return;
            int pad = Pixels(GraphDpi, 8);
            if (current)
                using (var mark = new SolidBrush(Success))
                    e.Graphics.FillRectangle(mark, e.Bounds.Left, e.Bounds.Top, Pixels(GraphDpi, 2), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, Rectangle.Inflate(e.Bounds, -pad, 0),
                Enabled ? Fg : Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ComboWindowInfo
        {
            public int Size;
            public Rectangle Item, Button; // Native RECT fields occupy the same four integers.
            public int ButtonState;
            public IntPtr Combo, Edit, List;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePaint
        {
            public IntPtr Dc;
            public int Erase;
            public Rectangle Rect;
            public int Restore, Update;
            int reserved0, reserved1, reserved2, reserved3, reserved4, reserved5, reserved6, reserved7;
        }

        [DllImport("user32.dll")]
        static extern bool GetComboBoxInfo(IntPtr window, ref ComboWindowInfo info);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr window, string application, string idList);

        [DllImport("user32.dll")]
        static extern IntPtr BeginPaint(IntPtr window, ref NativePaint paint);

        [DllImport("user32.dll")]
        static extern bool EndPaint(IntPtr window, ref NativePaint paint);
    }
}
