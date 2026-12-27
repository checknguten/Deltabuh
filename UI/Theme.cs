using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SteamDelta;

static class Ink
{
    public static readonly Color Canvas = Color.FromArgb(22, 23, 30), Panel = Color.FromArgb(33, 34, 44),
        Border = Color.FromArgb(57, 58, 73), Paper = Color.FromArgb(239, 239, 248), Dim = Color.FromArgb(169, 171, 193),
        Indigo = Color.FromArgb(102, 83, 222), Selected = Color.FromArgb(54, 48, 88), Green = Color.FromArgb(104, 218, 180),
        Amber = Color.FromArgb(255, 195, 120), Red = Color.FromArgb(255, 143, 148);
    static readonly Dictionary<string, Bitmap> images = new();
    public static Bitmap Glyph(string icon)
    {
        if (images.TryGetValue(icon, out var image)) return image;
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream(asm.GetManifestResourceNames().Single(n => n.EndsWith("." + icon + ".png")))!;
        using var raw = new Bitmap(s);
        return images[icon] = new Bitmap(raw);
    }
    public static string Size(long bytes)
    {
        double n = bytes;
        int i = 0;
        while (n >= 1024 && i < 4) { n /= 1024; i++; }
        return $"{n:0.##} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[i]}";
    }
    public static void Surface(Graphics g, Rectangle bounds, Color fill, Color stroke, int radius)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int d = radius * 2;
        using var curve = new GraphicsPath();
        curve.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        curve.AddArc(bounds.Right - d - 1, bounds.Y, d, d, 270, 90);
        curve.AddArc(bounds.Right - d - 1, bounds.Bottom - d - 1, d, d, 0, 90);
        curve.AddArc(bounds.X, bounds.Bottom - d - 1, d, d, 90, 90);
        curve.CloseFigure();
        using var brush = new SolidBrush(fill);
        using var pen = new Pen(stroke);
        g.FillPath(brush, curve);
        g.DrawPath(pen, curve);
    }
}

sealed class Tile : Button
{
    public string Glyph = "";
    public bool Primary, Field;
    public bool Selected { get; set; }
    public bool Danger { get; set; }
    bool hover, pressed;
    public Tile()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        UseVisualStyleBackColor = false;
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent!.BackColor);
        int px(int v) => (int)Math.Round(v * DeviceDpi / 96d);
        Color fill = !Enabled ? Ink.Panel : pressed ? Ink.Selected : Primary ? hover ? Color.FromArgb(124, 106, 244) : Ink.Indigo :
            Selected ? Ink.Selected : hover ? Danger ? Color.FromArgb(100, 48, 62) : Ink.Border : Ink.Panel;
        Ink.Surface(g, ClientRectangle, fill, Focused && ShowFocusCues ? Ink.Paper : Selected ? Ink.Indigo : Primary && Enabled ? fill : Ink.Border, px(7));
        int icon = Glyph == "" ? 0 : px(17);
        const TextFormatFlags metrics = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        var flags = metrics | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        int gap = icon > 0 && Text.Length > 0 ? px(7) : 0;
        int w = Text.Length == 0 ? 0 : TextRenderer.MeasureText(g, Text, Font,
            new Size(int.MaxValue, int.MaxValue), metrics).Width;
        int x = Field ? px(12) : Math.Max(px(5), (Width - w - icon - gap) / 2);
        if (icon > 0)
        {
            var dest = new Rectangle(x, (Height - icon) / 2, icon, icon);
            if (Enabled) g.DrawImage(Ink.Glyph(Glyph), dest);
            else
            {
                using var faded = new Bitmap(Ink.Glyph(Glyph), icon, icon);
                ControlPaint.DrawImageDisabled(g, faded, dest.X, dest.Y, fill);
            }
        }
        if (Text.Length == 0) return;
        x += icon + gap;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x - px(4), Height), Enabled ? ForeColor : Ink.Dim, flags);
    }
}

sealed class Rail : Control
{
    public double Fraction;
    public Rail() { DoubleBuffered = true; BackColor = Ink.Border; }
    protected override void OnPaint(PaintEventArgs e)
    {
        using var brush = new SolidBrush(Ink.Indigo);
        e.Graphics.FillRectangle(brush, 0, 0, (int)(Width * Fraction), Height);
    }
}

class Window : Form
{
    readonly ToolTip tips = new() { InitialDelay = 320, ReshowDelay = 120, AutoPopDelay = 10000 };
    readonly Label status;
    readonly Rail rail;
    readonly List<(Control control, Func<int, int, Rectangle> bounds)> layout = [];
    protected readonly Font Bold = new("Segoe UI Semibold", 9.75f);
    protected readonly Font Small = new("Segoe UI", 9f);
    protected CancellationTokenSource? running;
    protected bool Busy => running != null;
    protected int ScalePx(int value) => (int)Math.Round(value * DeviceDpi / 96d);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected Window(string role, int width, int height, bool dialog = false)
    {
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Ink.Canvas;
        ForeColor = Ink.Paper;
        Text = "SteamDelta " + role;
        if (!dialog) Text += " " + typeof(Window).Assembly.GetName().Version!.ToString(3);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = dialog ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
        ClientSize = new(ScalePx(width), ScalePx(height));
        MinimumSize = Size;
        if (dialog) { FormBorderStyle = FormBorderStyle.FixedDialog; MinimizeBox = MaximizeBox = false; ShowInTaskbar = false; }
        else
        {
            Place(new PictureBox { Image = Icon!.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom }, (_, _) => new(20, 14, 34, 34));
            Place(Caption("SteamDelta", new Font("Segoe UI Semibold", 14)), (_, _) => new(62, 12, 114, 38));
            Place(Caption(role.ToUpperInvariant(), Bold, Color.FromArgb(174, 158, 255)), (_, _) => new(179, 12, 90, 38));
        }
        rail = Place(new Rail(), (w, h) => new(20, h - 48, w - 40, 4));
        status = Place(Caption("", Small, Ink.Dim), (w, h) => new(20, h - 42, w - 40, 36));
        FormClosing += (_, e) => { if (Busy) { e.Cancel = true; Say("Stop the current operation before closing.", Ink.Amber); } };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            int yes = 1;
            DwmSetWindowAttribute(Handle, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19, ref yes, 4);
        }
    }
    protected T Place<T>(T c, Func<int, int, Rectangle> bounds) where T : Control
    {
        layout.Add((c, bounds));
        Controls.Add(c);
        PerformLayout();
        return c;
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (layout == null) return;
        foreach (var (c, rect) in layout)
        {
            var b = rect(ClientSize.Width * 96 / DeviceDpi, ClientSize.Height * 96 / DeviceDpi);
            c.SetBounds(ScalePx(b.X), ScalePx(b.Y), ScalePx(b.Width), ScalePx(b.Height));
        }
    }
    protected Label Caption(string text, Font? font = null, Color? color = null) => new()
    { Text = text, ForeColor = color ?? Ink.Paper, Font = font ?? Font, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
    protected Tile Button(string text, string icon, string tip, Action action, bool primary = false)
    {
        var tile = new Tile { Text = text, Glyph = icon, AccessibleName = tip, Primary = primary, ForeColor = Ink.Paper, Font = Bold };
        tile.Click += (_, _) => { try { action(); } catch (Exception e) { Fail(e); } };
        tips.SetToolTip(tile, tip);
        return tile;
    }
    protected void Say(string text, Color? color = null)
    {
        status.ForeColor = color ?? Ink.Dim;
        status.Text = text;
        tips.SetToolTip(status, text);
    }
    protected static void Record(string operation)
    {
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamDelta"));
            var path = Path.Combine(dir.FullName, Application.ProductName + ".log");
            if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Move(path, path + ".old", true);
            File.AppendAllText(path, $"{DateTime.UtcNow:u} {operation}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    protected void Fail(Exception ex)
    {
        Record("Failed: " + ex.GetType().Name);
        Say(Error(ex), Ink.Red);
    }
    protected static string Error(Exception e) => e switch
    {
        OperationCanceledException => "Operation stopped.",
        InvalidDataException or IOException or UnauthorizedAccessException => e.Message,
        TimeoutException => "Request timed out. Check connectivity and retry.",
        _ => $"Operation failed ({e.GetType().Name}). Check the input and account access."
    };
    protected Action<Meter> Reporter()
    {
        var clock = Stopwatch.StartNew();
        long last = -500, initial = -1;
        return m =>
        {
            long ms = clock.ElapsedMilliseconds;
            if (initial < 0) initial = m.Done;
            if (ms - last < 180 && m.Done < m.Total) return;
            last = ms;
            double rate = (m.Done - initial) * 1000d / Math.Max(1, ms);
            double fraction = m.Total == 0 ? 1 : (double)m.Done / m.Total;
            string eta = rate <= 0 ? "" : $"   ·   {Ink.Size((long)rate)}/s   ·   {TimeSpan.FromSeconds(Math.Min(864000, (m.Total - m.Done) / rate)):g} left";
            BeginInvoke(() =>
            {
                rail.Fraction = fraction;
                rail.Invalidate();
                Say($"{fraction:P0}   ·   {Ink.Size(m.Done)} / {Ink.Size(m.Total)}{eta}   ·   {m.Stage}");
            });
        };
    }
    protected void ResetBar() { rail.Fraction = 0; rail.Invalidate(); }
    protected string? Open(string extension)
    {
        using var d = new OpenFileDialog { Filter = $"SteamDelta (*.{extension})|*.{extension}" };
        return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
    }
    protected string? Folder(string title)
    {
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
    }
    protected bool Confirm(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo,
        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    protected override void Dispose(bool disposing)
    {
        if (disposing) { tips.Dispose(); Small.Dispose(); Bold.Dispose(); }
        base.Dispose(disposing);
    }
}
