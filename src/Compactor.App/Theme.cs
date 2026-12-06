using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Compactor.App;

static class Theme
{
    public static readonly Color Bg = Color.FromArgb(22, 22, 26);
    public static readonly Color Panel = Color.FromArgb(33, 33, 39);
    public static readonly Color PanelHover = Color.FromArgb(45, 45, 54);
    public static readonly Color Border = Color.FromArgb(62, 62, 74);
    public static readonly Color Text = Color.FromArgb(236, 236, 241);
    public static readonly Color Muted = Color.FromArgb(150, 150, 165);
    public static readonly Color Accent = Color.FromArgb(124, 92, 255);
    public static readonly Color AccentHover = Color.FromArgb(143, 116, 255);
    public static readonly Color AccentDim = Color.FromArgb(44, 37, 78);
    public static readonly Color Good = Color.FromArgb(94, 214, 140);
    public static readonly Color Bad = Color.FromArgb(255, 110, 110);

    public static Font MonoFont(float size)
    {
        foreach (var name in new[] { "Cascadia Mono", "Consolas" })
            if (FontFamily.Families.Any(f => f.Name == name)) return new Font(name, size);
        return new Font(FontFamily.GenericMonospace, size);
    }

    public static Label Label(string text, bool muted = false) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = muted ? Muted : Text,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(10, 7, 4, 0),
    };

    public static Button PrimaryButton(string text)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Accent,
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 10F),
            Size = new Size(140, 36),
            Margin = new Padding(0, 0, 8, 0),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = AccentHover;
        b.EnabledChanged += (_, _) => b.BackColor = b.Enabled ? Accent : PanelHover;
        return b;
    }

    public static Button SecondaryButton(string text)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Panel,
            ForeColor = Text,
            AutoSize = true,
            MinimumSize = new Size(0, 36),
            Padding = new Padding(8, 0, 8, 0),
            Margin = new Padding(0, 0, 8, 0),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };
        b.FlatAppearance.BorderColor = Border;
        b.FlatAppearance.MouseOverBackColor = PanelHover;
        return b;
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ------------------------------------------------------------ icon

    /// <summary>A rounded violet square with two chevrons squeezing a bar: "compact".</summary>
    public static Bitmap RenderIcon(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        float s = size;
        var rect = new RectangleF(s * 0.03f, s * 0.03f, s * 0.94f, s * 0.94f);
        using (var path = RoundedRect(rect, s * 0.22f))
        using (var brush = new LinearGradientBrush(rect, Color.FromArgb(158, 122, 255), Color.FromArgb(98, 64, 232), 90f))
            g.FillPath(brush, path);

        using var pen = new Pen(Color.White, Math.Max(1.6f, s * 0.09f))
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
        };
        float cx = s / 2, w = s * 0.25f;
        g.DrawLines(pen, [new PointF(cx - w, s * 0.20f), new PointF(cx, s * 0.36f), new PointF(cx + w, s * 0.20f)]);
        g.DrawLines(pen, [new PointF(cx - w, s * 0.80f), new PointF(cx, s * 0.64f), new PointF(cx + w, s * 0.80f)]);
        g.DrawLine(pen, cx - s * 0.30f, s * 0.5f, cx + s * 0.30f, s * 0.5f);
        return bmp;
    }

    public static Icon CreateIcon()
    {
        var ms = new MemoryStream();
        WriteIco(ms, 16, 20, 24, 32, 48, 64, 256);
        ms.Position = 0;
        return new Icon(ms);
    }

    /// <summary>Writes a multi-size .ico (PNG-compressed entries).</summary>
    public static void WriteIco(Stream stream, params int[] sizes)
    {
        var pngs = sizes.Select(s =>
        {
            using var bmp = RenderIcon(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }).ToList();

        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write((short)0);
        w.Write((short)1);
        w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            w.Write(dim);
            w.Write(dim);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(pngs[i].Length);
            w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }
}

/// <summary>The big "drop videos here" target.</summary>
sealed class DropZone : Control
{
    bool hot, hover;

    public DropZone()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        Cursor = Cursors.Hand;
        AllowDrop = true;
    }

    /// <summary>Highlighted while files are dragged over the window.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Hot
    {
        get => hot;
        set { if (hot != value) { hot = value; Invalidate(); } }
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float k = DeviceDpi / 96f;

        var r = new RectangleF(1.5f * k, 1.5f * k, Width - 3f * k, Height - 3f * k);
        using (var path = Theme.RoundedRect(r, 12 * k))
        {
            using (var fill = new SolidBrush(hot ? Theme.AccentDim : hover ? Theme.PanelHover : Theme.Panel))
                g.FillPath(fill, path);
            using var pen = new Pen(hot || hover ? Theme.Accent : Theme.Border, 1.6f * k) { DashStyle = DashStyle.Dash };
            g.DrawPath(pen, path);
        }

        using var iconFont = new Font(IconFontName(), 26f);
        using var titleFont = new Font("Segoe UI Semibold", 12.5f);
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding;
        const string title = "Drop videos here", sub = "folders too · or click to browse";
        var iconSize = TextRenderer.MeasureText(g, "", iconFont, Size.Empty, flags);
        var titleSize = TextRenderer.MeasureText(g, title, titleFont, Size.Empty, flags);
        var subSize = TextRenderer.MeasureText(g, sub, Font, Size.Empty, flags);
        int gap = (int)(8 * k);
        int total = iconSize.Height + gap + titleSize.Height + (int)(2 * k) + subSize.Height;
        int y = (Height - total) / 2;

        TextRenderer.DrawText(g, "", iconFont, new Rectangle(0, y, Width, iconSize.Height), hot || hover ? Theme.Accent : Theme.Muted, flags);
        y += iconSize.Height + gap;
        TextRenderer.DrawText(g, title, titleFont, new Rectangle(0, y, Width, titleSize.Height), Theme.Text, flags);
        y += titleSize.Height + (int)(2 * k);
        TextRenderer.DrawText(g, sub, Font, new Rectangle(0, y, Width, subSize.Height), Theme.Muted, flags);
    }

    static string IconFontName() =>
        FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
}

/// <summary>A thin rounded progress bar in the accent color.</summary>
sealed class SlimProgress : Control
{
    double value;

    public SlimProgress()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => value;
        set { double v = Math.Clamp(value, 0, 1); if (Math.Abs(v - this.value) > 0.0005) { this.value = v; Invalidate(); } }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0, 0, Width - 1, Height - 1);
        float radius = Height / 2f;
        using (var p = Theme.RoundedRect(track, radius))
        using (var b = new SolidBrush(Theme.Panel))
            g.FillPath(b, p);
        if (value <= 0) return;
        var fill = new RectangleF(0, 0, Math.Max(Height, (float)((Width - 1) * value)), Height - 1);
        using (var p = Theme.RoundedRect(fill, radius))
        using (var b = new SolidBrush(Theme.Accent))
            g.FillPath(b, p);
    }
}

/// <summary>Shows encode progress on the app's taskbar button.</summary>
sealed class TaskbarProgress
{
    readonly ITaskbarList3? taskbar;

    public TaskbarProgress()
    {
        try
        {
            taskbar = (ITaskbarList3)new TaskbarListClass();
            taskbar.HrInit();
        }
        catch (Exception) { taskbar = null; }
    }

    public void Set(IntPtr hwnd, double fraction)
    {
        try
        {
            taskbar?.SetProgressState(hwnd, 2 /* normal */);
            taskbar?.SetProgressValue(hwnd, (ulong)(Math.Clamp(fraction, 0, 1) * 1000), 1000);
        }
        catch (Exception) { }
    }

    public void Clear(IntPtr hwnd)
    {
        try { taskbar?.SetProgressState(hwnd, 0 /* none */); } catch (Exception) { }
    }

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int flags);
    }

    [ComImport, Guid("56fdf344-fd6d-11d0-958a-006097c9a090"), ClassInterface(ClassInterfaceType.None)]
    class TaskbarListClass;
}
