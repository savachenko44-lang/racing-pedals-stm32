using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

public partial class MainForm
{
    sealed class DialogShade : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
    }

    const int WmSetRedraw = 0x000B;

    // E13.2 (rev3): после «Отмены» калибровки владелец не должен показать
    // промежуточный кадр. Прошивка восстанавливает baseline только после
    // CAL*_CANCEL; до этого момента окно остаётся замороженным и открывается
    // один раз уже в восстановленном состоянии. Таймер — страховка от
    // зависания, если контроллер не ответит (штатный таймаут ответа 1000 мс).
    bool repaintHeldAfterCancel;
    Timer repaintHoldTimer;

    void HoldRepaintAfterCalibrationCancel()
    {
        if (!IsHandleCreated || IsDisposed) return;
        repaintHeldAfterCancel = true;
        if (repaintHoldTimer == null)
        {
            repaintHoldTimer = new Timer { Interval = 1000 };
            repaintHoldTimer.Tick += (s, e) => ResumeOwnerRepaint();
        }
        repaintHoldTimer.Stop();
        repaintHoldTimer.Start();
    }

    // Освобождает заморозку, если она была выставлена отменой калибровки.
    internal void ResumeOwnerRepaint()
    {
        if (!repaintHeldAfterCancel) return;
        ForceOwnerRepaint();
    }

    // Безусловно снимает заморозку и перерисовывает владельца одним кадром.
    internal void ForceOwnerRepaint()
    {
        if (repaintHoldTimer != null) repaintHoldTimer.Stop();
        repaintHeldAfterCancel = false;
        if (IsDisposed || !IsHandleCreated) return;
        SendMessage(Handle, WmSetRedraw, (IntPtr)1, IntPtr.Zero);
        Invalidate(true);
        Update();
    }

    DialogResult ShowOwnedDialog(Form dialog, Form owner = null)
    {
        owner = owner ?? this;
        if (HC) return dialog.ShowDialog(owner);
        using (var shade = new DialogShade
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Bounds = owner.RectangleToScreen(owner.ClientRectangle),
            BackColor = Color.Black,
            Opacity = .58
        })
        {
            shade.Show(owner);
            // Пока модальное окно и затемнение открыты, владелец не перерисовывается:
            // иначе его фон/контролы успевают мигнуть под полупрозрачным overlay.
            // После закрытия владелец отрисовывается один раз — до снятия затемнения.
            bool freeze = owner.IsHandleCreated;
            if (freeze) SendMessage(owner.Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            try
            {
                return dialog.ShowDialog(owner);
            }
            finally
            {
                if (freeze)
                {
                    var main = owner as MainForm;
                    var calibration = dialog as CalibrationDialogBase;
                    if (main != null && calibration != null && calibration.CancelSentOnClose)
                    {
                        // Отмена уже отправлена; сначала дожидаемся восстановления
                        // baseline, чтобы не показать кадр с прежними значениями.
                        main.HoldRepaintAfterCalibrationCancel();
                    }
                    else if (main != null)
                    {
                        main.ForceOwnerRepaint();
                    }
                    else
                    {
                        SendMessage(owner.Handle, WmSetRedraw, (IntPtr)1, IntPtr.Zero);
                        owner.Invalidate(true);
                        owner.Update();
                    }
                }
            }
        }
    }

    Form CreateDialog(string title, Size clientSize, out TableLayoutPanel layout, out Button close,
        ButtonGlyph glyph = ButtonGlyph.None)
    {
        var dialog = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent, ClientSize = clientSize,
            Font = Font, ForeColor = Fg, BackColor = Bg,
            AutoScaleDimensions = new SizeF(96, 96), AutoScaleMode = AutoScaleMode.Dpi
        };
        var card = new GraphitePanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(17, 10, 17, 12) };
        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Bg };
        layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        card.Controls.Add(layout);
        viewport.Controls.Add(card);
        dialog.Controls.Add(viewport);
        if (!HC)
        {
            dialog.SizeChanged += (s, e) => SetDialogRegion(dialog);
            dialog.HandleCreated += (s, e) => SetDialogRegion(dialog);
        }

        var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 3), BackColor = Color.Transparent };
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, glyph == ButtonGlyph.None ? 0 : 38));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        if (glyph != ButtonGlyph.None)
        {
            var mark = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            mark.Paint += (s, e) =>
            {
                int size = Pixels(e.Graphics.DpiX, 25);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                DrawButtonGlyph(e.Graphics, 0, (mark.Height - size) / 2, size, Fg, glyph);
            };
            heading.Controls.Add(mark, 0, 0);
        }
        heading.Paint += (s, e) =>
        {
            using (var pen = new Pen(Border))
                e.Graphics.DrawLine(pen, 0, heading.Height - 1, heading.Width, heading.Height - 1);
        };
        heading.Controls.Add(new Label
        {
            Text = title, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Fg,
            Font = new Font("Segoe UI", 16F, FontStyle.Bold), Margin = Padding.Empty, BackColor = Color.Transparent
        }, 1, 0);
        close = MakeButton("×", false);
        close.Size = new Size(35, 33);
        close.Anchor = AnchorStyles.Right;
        close.AccessibleName = "Закрыть";
        close.DialogResult = DialogResult.Cancel;
        dialog.CancelButton = close;
        heading.Controls.Add(close, 2, 0);
        layout.Controls.Add(heading, 0, 0);
        Button topClose = close;
        dialog.Load += (s, e) =>
        {
            Rectangle work = Screen.FromControl(dialog.Owner ?? dialog).WorkingArea;
            Size preferred = dialog.ClientSize;
            bool scroll = preferred.Height > work.Height;
            if (!scroll && preferred.Width <= work.Width) return;
            dialog.ClientSize = new Size(Math.Min(preferred.Width, work.Width), Math.Min(preferred.Height, work.Height));
            if (scroll)
            {
                card.Dock = DockStyle.None;
                card.Size = new Size(dialog.ClientSize.Width - SystemInformation.VerticalScrollBarWidth, preferred.Height);
                dialog.ActiveControl = topClose;
                viewport.PerformLayout();
            }
            dialog.Location = new Point(Math.Max(work.Left, Math.Min(dialog.Left, work.Right - dialog.Width)),
                Math.Max(work.Top, Math.Min(dialog.Top, work.Bottom - dialog.Height)));
        };
        return dialog;
    }

    static void SetDialogRegion(Form dialog)
    {
        using (var g = dialog.CreateGraphics())
        using (var shape = RoundedRect(dialog.ClientRectangle, Pixels(g.DpiX, 14)))
        {
            Region previous = dialog.Region;
            dialog.Region = new Region(shape);
            if (previous != null) previous.Dispose();
        }
    }

    Form CreateSettingsDialog()
    {
        TableLayoutPanel layout;
        Button close;
        var dialog = CreateDialog("Настройки", new Size(592, 224), out layout, out close, ButtonGlyph.Settings);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var ports = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, Margin = Padding.Empty, BackColor = Color.Transparent };
        ports.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ports.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ports.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ports.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var portLabel = MakeLabel("COM-порт:");
        portLabel.Anchor = AnchorStyles.Left;
        ports.Controls.Add(portLabel, 0, 0);
        portCombo = new RaceComboBox
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(4, 10, 8, 4), AccessibleName = "COM-порт"
        };
        ports.Controls.Add(portCombo, 1, 0);
        var refresh = MakeButton("Обновить", false, ButtonGlyph.Reset);
        refresh.Anchor = AnchorStyles.Right;
        refresh.Click += (s, e) => { RefreshPorts(); if (autoConnectEnabled) TryAutoConnect(); };
        ports.Controls.Add(refresh, 2, 0);
        connectBtn = MakeButton("Подключить", false, ButtonGlyph.Link);
        connectBtn.Width = 126;
        connectBtn.Anchor = AnchorStyles.Right;
        connectBtn.Click += (s, e) => ToggleConnect();
        ports.Controls.Add(connectBtn, 3, 0);
        layout.Controls.Add(ports, 0, 1);

        var link = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, BackColor = Color.Transparent, Margin = Padding.Empty };
        var result = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, BackColor = Color.Transparent, Margin = Padding.Empty };
        Action sync = () =>
        {
            link.Text = statusLbl.Text;
            link.ForeColor = statusLbl.ForeColor;
            result.Text = commandLbl.Text;
            result.ForeColor = commandLbl.ForeColor;
            toolTips.SetToolTip(result, string.IsNullOrEmpty(result.Text) ? null : result.Text);
        };
        statusLbl.TextChanged += (s, e) => sync();
        statusLbl.ForeColorChanged += (s, e) => sync();
        commandLbl.TextChanged += (s, e) => sync();
        commandLbl.ForeColorChanged += (s, e) => sync();
        sync();
        layout.Controls.Add(link, 0, 2);
        layout.Controls.Add(result, 0, 3);

        var format = MakeButton("Полный сброс", true, ButtonGlyph.Reset);
        format.Size = new Size(234, 37);
        format.Anchor = AnchorStyles.None;
        format.Click += (s, e) => ConfirmDeviceCommand("FORMAT", () => ConfirmFormat(dialog));
        deviceControls.Add(format);
        layout.Controls.Add(format, 0, 4);
        dialog.VisibleChanged += (s, e) => { if (dialog.Visible) dialog.ActiveControl = portCombo; };
        return dialog;
    }

    bool ConfirmFormat(Form settings)
    {
        return ShowMessageDialog(settings, "Подтвердите полный сброс",
            "Настройки обеих педалей будут возвращены к заводским значениям. Отпустите педали для автонуля. Пресеты на ПК сохранятся.",
            ButtonGlyph.Warning, "Сбросить") == DialogResult.Yes;
    }

    bool ConfirmReset()
    {
        return ShowMessageDialog(this, "Сбросить все настройки",
            "Для обеих педалей будут сброшены диапазон хода, мёртвая зона и режим кривой.\n\n" +
            "Калибровочные нули, точки пользовательских кривых и пресеты на ПК сохранятся.",
            ButtonGlyph.Warning, "Сбросить") == DialogResult.Yes;
    }

    bool ConfirmPresetOverwrite(string name)
    {
        return ShowMessageDialog(this, "Перезапись пресета",
            "Пресет „" + name + "“ уже существует. Вы хотите заменить его текущей кривой?",
            ButtonGlyph.None, "Перезаписать") == DialogResult.Yes;
    }

    bool ConfirmPresetDeletion(string name)
    {
        return ShowMessageDialog(this, "Удаление пресета", "Удалить пресет „" + name + "“?",
            ButtonGlyph.None, "Удалить") == DialogResult.Yes;
    }

    static FlowLayoutPanel AddDialogButtons(TableLayoutPanel layout, int row)
    {
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
            BackColor = Color.Transparent, Margin = Padding.Empty, TabIndex = row
        };
        layout.Controls.Add(buttons, 0, row);
        return buttons;
    }

    DialogResult ShowMessageDialog(Form owner, string title, string text, ButtonGlyph glyph, string action = null)
    {
        TableLayoutPanel layout;
        Button close;
        const int width = 470;
        int messageHeight = TextRenderer.MeasureText(text, Font, new Size(Pixels(GraphDpi, width - 46), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        int height = Math.Max(178, Math.Min(330, 130 + (int)Math.Ceiling(messageHeight * 96f / GraphDpi)));
        using (var dialog = CreateDialog(title, new Size(width, height), out layout, out close, glyph))
        using (var tooltip = new ToolTip())
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            var message = new Label
            {
                Text = text,
                Dock = DockStyle.Fill, ForeColor = Fg, BackColor = Color.Transparent,
                AutoEllipsis = true, UseMnemonic = false, Margin = new Padding(2, 9, 2, 4)
            };
            tooltip.SetToolTip(message, message.Text);
            layout.Controls.Add(message, 0, 1);
            var buttons = AddDialogButtons(layout, 2);
            bool confirm = action != null;
            if (confirm)
            {
                var destructive = MakeButton(action, true);
                destructive.Width = 145;
                destructive.DialogResult = DialogResult.Yes;
                buttons.Controls.Add(destructive);
            }
            var safe = MakeButton(confirm ? "Отмена" : "OK", false);
            safe.DialogResult = confirm ? DialogResult.Cancel : DialogResult.OK;
            buttons.Controls.Add(safe);
            dialog.CancelButton = dialog.AcceptButton = safe;
            dialog.ActiveControl = safe;
            return ShowOwnedDialog(dialog, owner);
        }
    }

    string PromptText(string caption, string prompt, string initial)
    {
        TableLayoutPanel layout;
        Button close;
        using (var dialog = CreateDialog(caption, new Size(410, 185), out layout, out close, ButtonGlyph.Save))
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(new Label
            {
                Text = prompt, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Fg, BackColor = Color.Transparent, Margin = new Padding(2, 0, 0, 0)
            }, 0, 1);

            var field = new Panel
            {
                Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(9, 6, 9, 0),
                Margin = new Padding(2, 1, 2, 6), TabIndex = 2
            };
            var input = new TextBox
            {
                Text = initial ?? "", AccessibleName = prompt, Dock = DockStyle.Top,
                BackColor = GraphBg, ForeColor = Fg, BorderStyle = BorderStyle.None
            };
            field.Paint += (s, e) =>
            {
                if (field.Width < 2 || field.Height < 2) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var bounds = new Rectangle(0, 0, field.Width - 1, field.Height - 1);
                using (var shape = RoundedRect(bounds, Pixels(e.Graphics.DpiX, 6)))
                using (var surface = new SolidBrush(GraphBg))
                using (var outline = new Pen(input.Focused ? Fg : Border))
                {
                    e.Graphics.FillPath(surface, shape);
                    e.Graphics.DrawPath(outline, shape);
                }
            };
            input.GotFocus += (s, e) => field.Invalidate();
            input.LostFocus += (s, e) => field.Invalidate();
            field.Controls.Add(input);
            layout.Controls.Add(field, 0, 2);

            var buttons = AddDialogButtons(layout, 3);
            var save = MakeButton("Сохранить", true);
            save.DialogResult = DialogResult.OK;
            var cancel = MakeButton("Отмена", false);
            cancel.DialogResult = DialogResult.Cancel;
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            dialog.AcceptButton = save;
            dialog.CancelButton = cancel;
            dialog.ActiveControl = input;
            input.SelectAll();
            return ShowOwnedDialog(dialog) == DialogResult.OK ? input.Text : null;
        }
    }

    sealed class AboutBrandPanel : Panel
    {
        public AboutBrandPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            if (HC || Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DrawDiagonal(e.Graphics, new PointF(Width * .095f, 0), new PointF(0, Height * .94f), Brake);
            DrawDiagonal(e.Graphics, new PointF(Width - 1, Height * .06f),
                new PointF(Width * .88f, Height - 1), Gas);
        }

        static void DrawDiagonal(Graphics g, PointF start, PointF end, Color color)
        {
            float dx = end.X - start.X, dy = end.Y - start.Y;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            float width = Scaled(g.DpiX, 32f);
            float nx = dy * width / length, ny = -dx * width / length;
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(new[] { new PointF(start.X - nx, start.Y - ny),
                    new PointF(start.X + nx, start.Y + ny), end });
                using (var glow = new PathGradientBrush(path))
                {
                    glow.CenterPoint = new PointF(start.X + dx * .24f, start.Y + dy * .24f);
                    glow.CenterColor = Color.FromArgb(104, color);
                    glow.SurroundColors = new[] { Color.FromArgb(0, color) };
                    g.FillPath(glow, path);
                }
            }
            using (var fade = new LinearGradientBrush(start, end, color, Color.FromArgb(0, color)))
            {
                fade.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { color, Color.FromArgb(185, color), Color.FromArgb(0, color) },
                    Positions = new[] { 0f, .28f, 1f }
                };
                using (var pen = new Pen(fade, Scaled(g.DpiX, 3.2f)))
                    g.DrawLine(pen, start, end);
            }
        }
    }

    static Bitmap LoadBrandImage()
    {
        using (Stream source = typeof(MainForm).Assembly.GetManifestResourceStream("RacingPedals.AppIcon.png"))
        using (var image = Image.FromStream(source))
            return new Bitmap(image);
    }

    void ShowAboutDialog()
    {
        TableLayoutPanel layout;
        Button close;
        using (var dialog = CreateDialog("О программе", new Size(534, 496), out layout, out close, ButtonGlyph.Info))
        using (var brandImage = LoadBrandImage())
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 139));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 137));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));

            var banner = new AboutBrandPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty };
            var brand = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
            brand.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
            brand.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            brand.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var icon = new PictureBox
            {
                Image = brandImage, SizeMode = PictureBoxSizeMode.Zoom,
                Dock = DockStyle.Fill, BackColor = Color.Transparent, Margin = Padding.Empty
            };
            brand.Controls.Add(icon, 0, 0);
            brand.Controls.Add(AboutLabel("RACING PEDALS", 22, FontStyle.Bold | FontStyle.Italic), 0, 1);
            brand.Controls.Add(AboutLabel("Версия " + AppVersion, 12, FontStyle.Regular), 0, 2);
            banner.Controls.Add(brand);
            layout.Controls.Add(banner, 0, 1);

            var details = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, BackColor = Color.Transparent,
                Margin = new Padding(17, 6, 17, 5)
            };
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
            AddAboutDetail(details, 0, "Контроллер:", "STM32F103 Blue Pill");
            AddAboutDetail(details, 1, "Прошивка:", "2.0.0");
            AddAboutDetail(details, 2, "Протокол:", "Racing Pedals " + ProtocolVersion);
            AddAboutDetail(details, 3, "Подключение:", "USB Virtual COM");
            AddAboutDetail(details, 4, "Версия приложения:", AppVersion);
            layout.Controls.Add(details, 0, 2);

            var credits = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, BackColor = Color.Transparent };
            credits.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            credits.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            credits.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var author = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.None, BackColor = Color.Transparent, Margin = Padding.Empty };
            var developed = AboutLabel("Developed by", 16, FontStyle.Bold);
            var sava = AboutLabel(" Sava", 16, FontStyle.Bold | FontStyle.Italic);
            developed.AutoSize = sava.AutoSize = true;
            sava.ForeColor = HC ? Fg : Gas;
            author.Controls.Add(developed);
            author.Controls.Add(sava);
            credits.Controls.Add(author, 0, 0);
            credits.Controls.Add(AboutLabel("Создано симрейсером для симрейсеров.", 11, FontStyle.Italic), 0, 1);
            credits.Controls.Add(AboutLabel("© 2026 Racing Pedals", 10, FontStyle.Regular), 0, 2);
            layout.Controls.Add(credits, 0, 3);

            var done = MakeButton("Закрыть", false);
            done.Width = 188;
            done.Anchor = AnchorStyles.None;
            done.DialogResult = DialogResult.Cancel;
            layout.Controls.Add(done, 0, 4);
            dialog.CancelButton = done;
            dialog.ActiveControl = done;
            ShowOwnedDialog(dialog);
        }
    }

    static Label AboutLabel(string text, float size, FontStyle style)
    {
        return new Label
        {
            Text = text, Font = new Font("Segoe UI", size, style), ForeColor = Fg,
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent, Margin = Padding.Empty
        };
    }

    static void AddAboutDetail(TableLayoutPanel details, int row, string name, string value)
    {
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
        var label = AboutLabel(name, 10.5f, FontStyle.Regular);
        label.TextAlign = ContentAlignment.MiddleLeft;
        var content = AboutLabel(value, 10.5f, FontStyle.Regular);
        content.TextAlign = ContentAlignment.MiddleLeft;
        details.Controls.Add(label, 0, row);
        details.Controls.Add(content, 1, row);
    }

    // ============================================================
    //  E9.1: Диалоги калибровки нуля и максимума
    // ============================================================

    // Компактный горизонтальный индикатор (тонкая полоса акцентного цвета).
    internal sealed class CalBar : Panel
    {
        public Color Fill { get; set; }
        int current;
        public int Value
        {
            get { return current; }
            set { int v = Math.Max(0, Math.Min(100, value)); if (v == current) return; current = v; Invalidate(); }
        }
        public CalBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            MinimumSize = new Size(0, 12);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int h = Math.Min(Height - 2, Math.Max(8, Pixels(g.DpiX, 15)));
            int top = (Height - h) / 2;
            var track = new Rectangle(0, top, Width - 1, h);
            using (var shape = RoundedRect(track, h / 2))
            using (var bg = new SolidBrush(GraphBg))
            using (var outline = new Pen(Border))
            {
                g.FillPath(bg, shape);
                g.DrawPath(outline, shape);
            }
            int w = (int)Math.Round((Width - 2) * current / 100.0);
            if (w > 0)
            {
                var fill = new Rectangle(1, top + 1, Math.Max(1, w), h - 2);
                using (var shape = RoundedRect(fill, (h - 2) / 2))
                using (var br = new SolidBrush(Fill))
                    g.FillPath(br, shape);
            }
        }
    }

    // E13.2: окна нуля и максимума — общее оформление в CalibrationDialogBase
    // (PedalsConfig.CalibrationUi.cs); здесь только автомат состояний и транзакции.
    sealed class CalibrateZeroDialog : CalibrationDialogBase
    {
        enum Stage { Ready, Collecting, Committing, Preview, Saved, Error }

        Stage stage = Stage.Ready;
        int candidateZeroVal, candidateSpanVal;

        public CalibrateZeroDialog(MainForm owner, bool isGas)
            : base(owner, isGas, false, ButtonGlyph.Crosshair, "Калибровка нуля " + (isGas ? "газа" : "тормоза"))
        {
            lblReadyCaption.Text = "";
            lblReadyInstruction.Text = "Будет измерено значение педали в состоянии покоя.\r\nПолностью отпустите педаль и уберите ногу.";
            lblReadyStage.Text = "";
            previewTitle = "Измерение выполнено!";

            FormClosed += (s, e) =>
            {
                if (!SuppressCancel && stage != Stage.Ready && stage != Stage.Saved &&
                    owner.IsHandleCreated && !owner.IsDisposed &&
                    owner.connection != null && !owner.connection.Closing)
                    CancelSentOnClose = owner.SendChange(owner.CalibrationAttemptCommand("CAL0_CANCEL", isGas));
            };
        }

        protected override bool PreviewLocked { get { return stage == Stage.Preview || stage == Stage.Saved; } }
        protected override bool IsMax { get { return false; } }

        // R4/M4: Collecting — только по ACK (ConfirmStarted), не по клику.
        protected override void OnStartClicked()
        {
            owner.SendChange(owner.CalibrationStartCommand(true, isGas));
        }

        protected override void OnRetryClicked()
        {
            owner.SendChange(owner.CalibrationAttemptCommand("CAL0_RETRY", isGas));
        }

        internal void ConfirmStarted()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ConfirmStarted)); return; }
            stage = Stage.Collecting;
            EnterMeasuring();
        }

        protected override void OnSaveClicked()
        {
            owner.SendChange(owner.CalibrationSaveCommand(true, isGas, candidateZeroVal, candidateSpanVal));
        }

        internal void ShowCandidate(int candidateZero, int candidateSpan, uint attemptId)
        {
            if (InvokeRequired) { BeginInvoke(new Action<int, int, uint>(ShowCandidate), candidateZero, candidateSpan, attemptId); return; }
            // E14.2 (§2.4): повторная сверка попытки внутри отложенного callback.
            if (owner.connection == null || owner.connection.ConfirmedAttempt != attemptId) return;
            // M4 (reaudit): COMMIT допустим только из Collecting — повторный
            // CANDIDATE вне фазы (Error/Preview/Ready) новый COMMIT не шлёт.
            if (stage != Stage.Collecting) return;
            candidateZeroVal = candidateZero;
            candidateSpanVal = candidateSpan;
            stage = Stage.Committing;
            EnterCommitting(); // E9.1: после корректного кандидата автоматически COMMIT (RAM-preview)
            owner.SendChange(owner.CalibrationAttemptCommand("CAL0_COMMIT", isGas));
        }

        internal void ShowPreview()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ShowPreview)); return; }
            stage = Stage.Preview;
            EnterPreview();
        }

        internal void ShowSaveResult(bool saved)
        {
            if (InvokeRequired) { BeginInvoke(new Action<bool>(ShowSaveResult), saved); return; }
            stage = saved ? Stage.Saved : Stage.Preview;
            EnterSaved(saved);
            if (saved)
            {
                heartbeatTimer.Stop();
                var close = new Timer { Interval = 1300 };
                close.Tick += (s, e) =>
                {
                    close.Stop();
                    close.Dispose();
                    if (!IsDisposed) DialogResult = DialogResult.OK;
                };
                close.Start();
            }
        }

        internal void ShowSaveRefusedProven()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ShowSaveRefusedProven)); return; }
            stage = Stage.Preview;
            EnterSavedRefusedProven();
        }

        internal void ShowError(string error)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(ShowError), error); return; }
            stage = Stage.Error;
            EnterError();
        }
    }

    sealed class CalibrateMaxDialog : CalibrationDialogBase
    {
        enum Stage { Ready, Collecting, Committing, Preview, Saved, Error }

        Stage stage = Stage.Ready;
        int candidateZeroVal, candidateSpanVal;

        public CalibrateMaxDialog(MainForm owner, bool isGas)
            : base(owner, isGas, isGas, ButtonGlyph.Gauge, "Калибровка максимума " + (isGas ? "газа" : "тормоза"))
        {
            lblReadyCaption.Text = "";
            lblReadyInstruction.Text = isMulti
                ? "Для калибровки потребуется 5 полных нажатий педали."
                : "Для калибровки потребуется одно полное нажатие педали.";
            lblReadyStage.Text = "";

            FormClosed += (s, e) =>
            {
                if (!SuppressCancel && stage != Stage.Ready && stage != Stage.Saved &&
                    owner.IsHandleCreated && !owner.IsDisposed &&
                    owner.connection != null && !owner.connection.Closing)
                    CancelSentOnClose = owner.SendChange(owner.CalibrationAttemptCommand("CALMAX_CANCEL", isGas));
            };
        }

        protected override bool PreviewLocked { get { return stage == Stage.Preview || stage == Stage.Saved; } }
        protected override bool IsMax { get { return true; } }

        // R4/M4: Collecting — только по ACK (ConfirmStarted), не по клику.
        protected override void OnStartClicked()
        {
            owner.SendChange(owner.CalibrationStartCommand(false, isGas));
        }

        protected override void OnRetryClicked()
        {
            owner.SendChange(owner.CalibrationAttemptCommand("CALMAX_RETRY", isGas));
        }

        internal void ConfirmStarted()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ConfirmStarted)); return; }
            stage = Stage.Collecting;
            EnterMeasuring();
        }

        protected override void OnSaveClicked()
        {
            owner.SendChange(owner.CalibrationSaveCommand(false, isGas, candidateZeroVal, candidateSpanVal));
        }

        internal void ShowCandidate(int candidateZero, int candidateSpan, uint attemptId)
        {
            if (InvokeRequired) { BeginInvoke(new Action<int, int, uint>(ShowCandidate), candidateZero, candidateSpan, attemptId); return; }
            if (owner.connection == null || owner.connection.ConfirmedAttempt != attemptId) return;
            // M4 (reaudit): COMMIT допустим только из Collecting — повторный
            // CANDIDATE вне фазы (Error/Preview/Ready) новый COMMIT не шлёт.
            if (stage != Stage.Collecting) return;
            candidateZeroVal = candidateZero;
            candidateSpanVal = candidateSpan;
            stage = Stage.Committing;
            EnterCommitting(); // E9.1: после корректного кандидата автоматически COMMIT (RAM-preview)
            owner.SendChange(owner.CalibrationAttemptCommand("CALMAX_COMMIT", isGas));
        }

        internal void ShowPreview()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ShowPreview)); return; }
            stage = Stage.Preview;
            EnterPreview();
        }

        internal void ShowSaveResult(bool saved)
        {
            if (InvokeRequired) { BeginInvoke(new Action<bool>(ShowSaveResult), saved); return; }
            stage = saved ? Stage.Saved : Stage.Preview;
            EnterSaved(saved);
            if (saved)
            {
                heartbeatTimer.Stop();
                var close = new Timer { Interval = 1300 };
                close.Tick += (s, e) =>
                {
                    close.Stop();
                    close.Dispose();
                    if (!IsDisposed) DialogResult = DialogResult.OK;
                };
                close.Start();
            }
        }

        internal void ShowSaveRefusedProven()
        {
            if (InvokeRequired) { BeginInvoke(new Action(ShowSaveRefusedProven)); return; }
            stage = Stage.Preview;
            EnterSavedRefusedProven();
        }

        internal void ShowError(string error)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(ShowError), error); return; }
            stage = Stage.Error;
            EnterError();
        }
    }
}
