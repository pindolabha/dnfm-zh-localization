using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

internal enum StatusTone { Normal, Success, Warning }

internal readonly record struct AssistantState(
    bool Ready, bool Finding, string Directory, bool Applying, bool Restoring, bool Guarding,
    bool Prepared, string Message, StatusTone Tone, bool WaitingForExit = false, bool CanCancel = false)
{
    public bool CanBrowse => Ready && !Finding && !Applying && !Guarding && !WaitingForExit;
    public bool ChooseFirst => Directory == null && CanBrowse;
    public bool CanAct => ChooseFirst || (Ready && !Finding && !WaitingForExit && Directory != null &&
        (!Applying || (Guarding && CanCancel && !Restoring)));
    public bool Busy => Finding || Applying;
    public string Command => ChooseFirst ? "选择游戏目录…" : Guarding ? "停止守护" : "开启汉化";
    public string Heading => !Ready ? "汉化资源不可用" :
        Finding ? "正在查找游戏" :
        Restoring ? "正在还原原版" :
        WaitingForExit ? "汉化已暂停" :
        Applying ? "正在准备汉化" :
        Directory == null ? "尚未选择游戏" :
        Guarding && Prepared ? "汉化已就绪" :
        Guarding ? Tone == StatusTone.Success ? "守护已开启" : "等待汉化" : "汉化未开启";
}

internal sealed record AssistantTheme(bool Dark, bool Contrast, Color Canvas, Color Surface, Color Ink,
    Color Muted, Color Accent, Color OnAccent, Color Neutral, Color Edge, Color Success, Color Warning)
{
    internal static AssistantTheme For(bool dark, bool contrast)
    {
        static Color Rgb(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));
        if (contrast)
            return new(false, true, SystemColors.Window, SystemColors.Window, SystemColors.WindowText,
                SystemColors.WindowText, SystemColors.Highlight, SystemColors.HighlightText, SystemColors.Window,
                SystemColors.WindowText, SystemColors.WindowText, SystemColors.WindowText);
        return dark
            ? new(true, false, Rgb(0x1C1C1E), Rgb(0x2C2C2E), Rgb(0xF5F5F7), Rgb(0xB9B9C1),
                Rgb(0x096BE0), Color.White, Rgb(0x404044), Rgb(0x414146), Rgb(0x49DB8A), Rgb(0xFFD18F))
            : new(false, false, Rgb(0xF5F5F7), Color.White, Rgb(0x1C1C1E), Rgb(0x60616B),
                Rgb(0x0668DC), Color.White, Rgb(0xEDEDF1), Rgb(0xE2E2E7), Rgb(0x0C9855), Rgb(0x994500));
    }

    internal void StyleMenu(ContextMenuStrip menu)
    {
        menu.ForeColor = Ink;
        menu.BackColor = Surface;
        menu.Renderer = Contrast ? new ToolStripSystemRenderer() :
            new ToolStripProfessionalRenderer(new MenuColors(this)) { RoundedEdges = false };
    }

    private sealed class MenuColors(AssistantTheme theme) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => theme.Surface;
        public override Color MenuBorder => theme.Edge;
        public override Color MenuItemBorder => theme.Neutral;
        public override Color MenuItemSelected => theme.Neutral;
        public override Color SeparatorDark => theme.Edge;
        public override Color SeparatorLight => theme.Surface;
    }

    internal static int Setting(string key, string name, int fallback)
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\" + key, name, null) is int value ? value : fallback; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return fallback; }
    }

    internal static AssistantTheme Current() => For(
        Setting(@"Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0, SystemInformation.HighContrast);

    // Let Windows manage the frame, hit testing, snapping and system menu.
    internal void MatchCaption(Form form)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        int dark = Dark ? 1 : 0, color = Contrast ? -1 : ColorTranslator.ToWin32(Canvas);
        DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            DwmSetWindowAttribute(form.Handle, 35, ref color, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

// All positions are logical pixels. Only the status medallion animates, and only during work.
internal sealed class AssistantView : Control
{
    private readonly Label heading = MakeLabel(ContentAlignment.MiddleCenter);
    private readonly Label message = MakeLabel(ContentAlignment.TopCenter);
    private readonly Label directoryCaption = MakeLabel(ContentAlignment.MiddleLeft);
    private readonly Label directory = new PathLabel { AutoSize = false, UseMnemonic = false };
    private readonly ToolTip tip = new();
    private readonly System.Windows.Forms.Timer spin = new() { Interval = 85 };
    private readonly Bitmap mark;
    private readonly List<Font> fonts = [];
    private int phase;
    private bool animate;
    private float scale = 1;
    private float textScale = 1;
    private Rectangle logo, card;
    private AssistantState state;

    internal readonly AssistantButton Primary = new() { TabIndex = 0 };
    internal readonly AssistantButton Browse = new() { TabIndex = 1, Text = "更改…", AccessibleName = "更改游戏目录" };
    internal readonly AssistantButton Guide = new() { TabIndex = 2, Text = "?", AccessibleName = "使用说明 (F1)", Glyph = ButtonGlyph.Help };
    internal AssistantTheme Theme { get; private set; } = AssistantTheme.For(false, false);

    internal AssistantView(Icon icon)
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        TabStop = false;
        using var large = new Icon(icon, 256, 256);
        mark = large.ToBitmap();
        directoryCaption.Text = "游戏目录";
        message.AccessibleRole = AccessibleRole.StatusBar;
        tip.SetToolTip(Guide, "使用说明 (F1)");
        Controls.AddRange([heading, message, directoryCaption, directory, Primary, Browse, Guide]);
        spin.Tick += (_, _) => { phase = (phase + 1) % 10; Invalidate(logo); };
    }

    private static Label MakeLabel(ContentAlignment alignment) => new()
    {
        TextAlign = alignment, AutoSize = false, UseMnemonic = false, TabStop = false, Margin = Padding.Empty
    };

    // Leave the drive and last folder visible. The tooltip and accessible name keep the full path.
    private sealed class PathLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e) => TextRenderer.DrawText(e.Graphics, Text, Font,
            ClientRectangle, ForeColor, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.PathEllipsis | TextFormatFlags.EndEllipsis);
    }

    internal void SetAppearance(AssistantTheme theme, int dpi, int textPercent, bool motion)
    {
        Theme = theme;
        scale = dpi / 96f;
        textScale = Math.Clamp(textPercent, 100, 225) / 100f;
        animate = motion && !theme.Contrast;
        Font Face(float size, bool bold = false, string family = "Microsoft YaHei UI")
        {
            float pixels = (float)Math.Round(size * scale * textScale);
            var style = bold ? FontStyle.Bold : FontStyle.Regular;
            var cached = fonts.Find(f => f.OriginalFontName == family && f.Style == style && f.Size == pixels);
            if (cached != null) return cached;
            var font = new Font(family, pixels, style, GraphicsUnit.Pixel);
            fonts.Add(font);
            return font;
        }

        SuspendLayout();
        BackColor = theme.Canvas;
        heading.Font = Face(24, true);
        heading.ForeColor = theme.Ink;
        message.Font = Face(15);
        directoryCaption.Font = Face(14);
        directoryCaption.ForeColor = theme.Muted;
        directory.Font = Face(16, true);
        directory.ForeColor = theme.Ink;
        directory.BackColor = directoryCaption.BackColor = theme.Surface;
        Primary.Font = Face(16, true);
        Browse.Font = Face(14);
        Guide.Font = Face(18, false, "Segoe UI Semibold");
        foreach (var b in new[] { Primary, Browse, Guide }) b.SetAppearance(theme, scale);
        Browse.BackColor = theme.Surface;
        ResumeLayout();
        // WinForms can keep the previous object when two fonts compare equal.
        // After a scale change only some sizes may have rounded to new values.
        fonts.RemoveAll(font =>
        {
            foreach (Control child in Controls)
                if (ReferenceEquals(child.Font, font)) return false;
            font.Dispose();
            return true;
        });
        ShowState(state);
    }

    internal void ShowState(AssistantState next)
    {
        if (IsDisposed) return;
        state = next;
        SuspendLayout();
        heading.Text = next.Heading;
        message.Text = next.Message;
        message.ForeColor = next.Tone == StatusTone.Warning ? Theme.Warning : Theme.Muted;
        directory.Text = next.Finding ? "查找中…" : next.Directory ?? "尚未选择";
        directory.AccessibleName = "游戏目录 " + directory.Text;
        tip.SetToolTip(directory, next.Directory);
        Browse.Visible = next.Directory != null;
        Browse.Enabled = next.CanBrowse;
        Guide.Enabled = !next.WaitingForExit;
        Primary.Text = next.Command;
        Primary.Enabled = next.CanAct;
        Primary.Glyph = next.ChooseFirst ? ButtonGlyph.None : next.Guarding ? ButtonGlyph.Stop : ButtonGlyph.Power;
        Primary.Prominent = !next.Guarding;
        ResumeLayout(true);
        SyncAnimation();
        Invalidate(true);
    }

    internal void SyncAnimation() =>
        spin.Enabled = animate && state.Busy && Visible && FindForm()?.WindowState == FormWindowState.Normal;

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncAnimation();
    }

    private int P(float value) => (int)Math.Round(scale * value);
    internal int CompactWidth => P(354 + 122 * (textScale - 1));
    internal int IdealWidth => P(440 + 176 * (textScale - 1));
    internal int MaximumWidth => IdealWidth + P(104);

    // Keep two lines free for progress, so ordinary status updates never move a command.
    internal int Measure(int width, bool arrange = false)
    {
        int pad = P(width < P(400) ? 18 : 26);
        int inner = width - pad * 2;
        int icon = P(84), top = P(14);
        int help = Math.Max(P(36), Guide.Font.Height + P(9));
        int titleY = top + icon + P(12);
        int titleH = heading.Font.Height + P(4);
        int bodyY = titleY + titleH + P(5);
        int measured = TextRenderer.MeasureText(message.Text, message.Font, new Size(inner, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        int bodyH = Math.Max(message.Font.Height * 2, measured) + P(2);
        int rowH = Math.Max(P(74), directoryCaption.Font.Height + directory.Font.Height + P(26));
        int rowY = bodyY + bodyH + P(10);
        int actionY = rowY + rowH + P(16);
        int actionH = Math.Max(P(48), Primary.Font.Height + P(20));
        if (arrange)
        {
            Guide.SetBounds(width - pad - help + P(6), P(8), help, help);
            logo = new Rectangle((width - icon) / 2, top, icon, icon);
            heading.SetBounds(pad, titleY, inner, titleH);
            message.SetBounds(pad, bodyY, inner, bodyH);
            card = new Rectangle(pad, rowY, inner, rowH);
            int more = Math.Max(P(76), TextRenderer.MeasureText(Browse.Text, Browse.Font).Width + P(24));
            int bh = Math.Max(P(34), Browse.Font.Height + P(14));
            Browse.SetBounds(card.Right - more - P(15), card.Y + (rowH - bh) / 2, more, bh);
            int left = card.Left + P(69);
            int available = (state.Directory == null ? card.Right : Browse.Left) - P(12) - left;
            int line = directoryCaption.Font.Height + P(2);
            int y = card.Y + (rowH - line - directory.Font.Height - P(2)) / 2;
            directoryCaption.SetBounds(left, y, available, line);
            directory.SetBounds(left, y + line, available, directory.Font.Height + P(2));
            Primary.SetBounds(pad, actionY, inner, actionH);
        }
        return actionY + actionH + P(26);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Width > 0 && fonts.Count > 0) Measure(Width, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (logo.Width == 0) return;
        g.DrawImage(mark, logo);
        if (state.Busy || state.Tone == StatusTone.Warning || state.Guarding && state.Prepared)
            DrawBadge(g);
        using var panel = Rounded(card, P(16));
        using var border = new Pen(Theme.Edge, Math.Max(1, scale));
        using var surface = new SolidBrush(Theme.Surface);
        g.FillPath(surface, panel);
        g.DrawPath(border, panel);
        DrawFolder(g);
    }

    private void DrawBadge(Graphics g)
    {
        var saved = g.Save();
        g.TranslateTransform(logo.Right - P(14), logo.Bottom - P(14));
        g.ScaleTransform(scale, scale);
        bool warning = state.Tone == StatusTone.Warning;
        var fill = state.Busy ? Theme.Surface : warning ? Theme.Warning : Theme.Success;
        using var outside = new SolidBrush(Theme.Canvas);
        using var inside = new SolidBrush(fill);
        g.FillEllipse(outside, -16, -16, 32, 32);
        g.FillEllipse(inside, -13, -13, 26, 26);
        using var pen = new Pen(Theme.Contrast || Theme.Dark ? Theme.Canvas : Color.White, 2.6f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (state.Busy)
        {
            for (int i = 0; i < 10; i++)
            {
                pen.Color = Color.FromArgb(animate ? 54 + ((i - phase + 10) % 10) * 22 : 255, Theme.Ink);
                g.DrawLine(pen, 0, -6, 0, -9);
                g.RotateTransform(36);
            }
        }
        else if (warning)
        {
            g.DrawLine(pen, 0, -6, 0, 1);
            g.DrawLine(pen, 0f, 5f, 0f, 5.3f);
        }
        else g.DrawLines(pen, new Point[] { new(-6, 0), new(-2, 4), new(6, -5) });
        g.Restore(saved);
    }

    private void DrawFolder(Graphics g)
    {
        var saved = g.Save();
        g.TranslateTransform(card.Left + P(17), card.Top + card.Height / 2 - P(16));
        g.ScaleTransform(scale, scale);
        using var back = new GraphicsPath();
        back.AddLine(0, 8, 0, 4);
        back.AddBezier(0, 4, 0, 1, 1, 0, 4, 0);
        back.AddLine(4, 0, 13, 0);
        back.AddBezier(13, 0, 16, 0, 17, 4, 20, 4);
        back.AddLine(20, 4, 34, 4);
        back.AddBezier(34, 4, 38, 4, 39, 5, 39, 9);
        back.AddLine(39, 9, 39, 25);
        back.AddLine(39, 25, 0, 25);
        back.CloseFigure();
        using var tab = new SolidBrush(Theme.Contrast ? Theme.Ink : Color.FromArgb(26, 131, 220));
        g.FillPath(tab, back);
        using var pages = Rounded(new RectangleF(2, 7, 35, 20), 3);
        using var paper = new SolidBrush(Theme.Contrast ? Theme.Surface : Color.FromArgb(221, 244, 255));
        g.FillPath(paper, pages);
        using var face = Rounded(new RectangleF(0, 9, 39, 23), 4);
        using var blue = new LinearGradientBrush(new Point(0, 8), new Point(0, 33),
            Color.FromArgb(121, 211, 255), Color.FromArgb(40, 156, 241));
        g.FillPath(Theme.Contrast ? tab : blue, face);
        g.Restore(saved);
    }

    internal static GraphicsPath Rounded(RectangleF area, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(2 * radius, Math.Min(area.Width, area.Height));
        path.AddArc(area.Left, area.Top, d, d, 180, 90);
        path.AddArc(area.Right - d, area.Top, d, d, 270, 90);
        path.AddArc(area.Right - d, area.Bottom - d, d, d, 0, 90);
        path.AddArc(area.Left, area.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            spin.Dispose();
            tip.Dispose();
            mark.Dispose();
            foreach (var font in fonts) font.Dispose();
            fonts.Clear();
        }
        base.Dispose(disposing);
    }
}

internal enum ButtonGlyph { None, Power, Stop, Help }

// Keep Button's keyboard, screen-reader and default-action behavior.
internal sealed class AssistantButton : Button
{
    private AssistantTheme theme = AssistantTheme.For(false, false);
    private float scale = 1;
    private bool hover, keyPressed;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal ButtonGlyph Glyph { get; set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool Prominent { get; set; }

    internal AssistantButton()
    {
        DoubleBuffered = true;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseMnemonic = false;
        Cursor = Cursors.Hand;
    }

    internal void SetAppearance(AssistantTheme colors, float dpiScale)
    {
        theme = colors;
        scale = dpiScale;
        BackColor = theme.Canvas;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Space) { keyPressed = true; Invalidate(); }
    }
    protected override void OnKeyUp(KeyEventArgs e) { keyPressed = false; Invalidate(); base.OnKeyUp(e); }
    protected override void OnLostFocus(EventArgs e) { keyPressed = false; base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        // Button can skip WM_ERASEBKGND. Clear the corners on every repaint.
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool help = Glyph == ButtonGlyph.Help;
        bool prominent = Enabled && Prominent;
        bool pressed = keyPressed || (Capture && ClientRectangle.Contains(PointToClient(MousePosition)));
        bool focus = Focused && ShowFocusCues;
        var bg = prominent ? theme.Accent : help && !hover ? theme.Canvas : theme.Neutral;
        var fg = prominent ? theme.OnAccent : !Enabled || help ? theme.Muted : theme.Ink;
        var area = new RectangleF(.6f, .6f, Width - 1.2f, Height - 1.2f);
        float radius = help || (Glyph == ButtonGlyph.None && !Prominent) ? Height / 2f : 14 * scale;
        using var outline = AssistantView.Rounded(area, radius);
        using var fill = new SolidBrush(bg);
        g.FillPath(fill, outline);
        if (Enabled && (pressed || hover) && !theme.Contrast)
        {
            using var tint = new SolidBrush(Color.FromArgb(pressed ? 40 : 16, theme.Dark && !prominent ? Color.White : Color.Black));
            g.FillPath(tint, outline);
        }
        if (focus || theme.Contrast)
        {
            float inset = (focus ? 2.6f : 1f) * scale;
            area.Inflate(-inset, -inset);
            var color = prominent ? theme.OnAccent : focus ? theme.Accent : theme.Edge;
            using var ring = new Pen(color, (focus ? 2 : 1) * scale);
            using var path = AssistantView.Rounded(area, radius - inset);
            g.DrawPath(ring, path);
        }
        var text = ClientRectangle;
        if (help)
        {
            float d = Height * .70f;
            using var ring = new Pen(fg, 1.45f * scale);
            g.DrawEllipse(ring, (Width - d) / 2, (Height - d) / 2, d, d);
            text.Offset(0, -(int)scale);
        }
        else if (Glyph is ButtonGlyph.Power or ButtonGlyph.Stop)
        {
            var sz = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding);
            int icon = (int)Math.Round(Font.Size * 1.08f), extra = icon + (int)Math.Round(8 * scale);
            float x = (Width - sz.Width - extra) / 2f, y = (Height - icon) / 2f;
            using var pen = new Pen(fg, icon * .12f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (Glyph == ButtonGlyph.Power)
            {
                g.DrawArc(pen, x + icon * .09f, y + icon * .12f, icon * .82f, icon * .82f, -53, 286);
                g.DrawLine(pen, x + icon / 2f, y + icon * .02f, x + icon / 2f, y + icon * .46f);
            }
            else
            {
                using var stop = AssistantView.Rounded(new RectangleF(x + icon * .1f, y + icon * .1f, icon * .8f, icon * .8f), icon * .21f);
                using var solid = new SolidBrush(fg);
                g.FillPath(solid, stop);
            }
            text.X += extra;
            text.Width -= extra;
        }
        TextRenderer.DrawText(g, Text, Font, text, fg, TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}
