using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// Click-through, non-activating topmost layered window showing a
/// per-pixel-alpha bitmap (port of the py _Layer in
/// desktop/control_overlay.py and the flash strips in
/// desktop/flash_overlay.py, both UpdateLayeredWindow + premultiplied
/// BGRA). Constant opacity is the breathing/fade control; the bitmap
/// itself carries the feathered artwork.
/// </summary>
internal sealed class OverlayForm : Form
{
    private readonly bool _excludeFromCapture;
    private Bitmap? _bitmap;
    private Point _location;
    private int _opacity = 255;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Breathes { get; set; } = true;

    public OverlayForm(bool excludeFromCapture = true)
    {
        _excludeFromCapture = excludeFromCapture;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        // are added in CreateParams; clicks pass through to the desktop.
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_excludeFromCapture)
            ControlWin32.SetWindowDisplayAffinity(Handle, ControlWin32.WdaExcludeFromCapture);
        Push();
    }

    public void SetBitmap(Bitmap bitmap, Point location)
    {
        // Premultiplied disposes the source bitmap, so capture the size
        // before handing it over; reading bitmap.Size afterwards throws
        // ArgumentException ("Parameter is not valid") from GDI+.
        var size = bitmap.Size;
        _bitmap?.Dispose();
        _bitmap = OverlayArt.Premultiplied(bitmap);
        _location = location;
        Bounds = new Rectangle(location, size);
        Push();
    }

    public void MoveTo(Point location)
    {
        if (_location == location) return;
        _location = location;
        Push();
    }

    public void SetOpacity(int opacity)
    {
        if (_opacity == opacity) return;
        _opacity = opacity;
        Push();
    }

    public void ShowTopmost()
    {
        if (!Visible) Show();
        SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0,
            0x0001 | 0x0002 | 0x0010 | 0x0040); // NOSIZE|NOMOVE|NOACTIVATE|SHOWWINDOW
    }

    private void Push()
    {
        if (_bitmap == null || !IsHandleCreated) return;
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        // A DIB section carries the premultiplied BGRA bytes (alpha
        // included) that UpdateLayeredWindow with AC_SRC_ALPHA reads;
        // Bitmap.GetHbitmap returns a device bitmap and drops alpha.
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = _bitmap.Width,
                Height = -_bitmap.Height, // top-down
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            },
        };
        var hBitmap = CreateDIBSection(
            memDc, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException(
                $"CreateDIBSection failed (Win32 error {error})");
        }
        var old = SelectObject(memDc, hBitmap);
        try
        {
            var data = _bitmap.LockBits(
                new Rectangle(0, 0, _bitmap.Width, _bitmap.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var rowBytes = _bitmap.Width * 4;
                var row = new byte[rowBytes];
                for (var y = 0; y < _bitmap.Height; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(data.Scan0, y * data.Stride), row, 0, rowBytes);
                    Marshal.Copy(row, 0, IntPtr.Add(bits, y * rowBytes), rowBytes);
                }
            }
            finally
            {
                _bitmap.UnlockBits(data);
            }
            var size = new NativeSize(_bitmap.Width, _bitmap.Height);
            var src = new NativePoint(0, 0);
            var dst = new NativePoint(_location.X, _location.Y);
            var blend = new BlendFunction
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = (byte)Math.Clamp(_opacity, 0, 255),
                AlphaFormat = 1, // AC_SRC_ALPHA
            };
            if (!UpdateLayeredWindow(Handle, screenDc, ref dst, ref size,
                    memDc, ref src, 0, ref blend, 2)) // ULW_ALPHA
            {
                throw new InvalidOperationException(
                    "UpdateLayeredWindow failed " +
                    $"(Win32 error {Marshal.GetLastWin32Error()})");
            }
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _bitmap?.Dispose();
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
        public NativePoint(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Cx, Cy;
        public NativeSize(int cx, int cy) { Cx = cx; Cy = cy; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public int Colors;
    }

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits,
        IntPtr section, uint offset);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr dstDc, ref NativePoint dst, ref NativeSize size,
        IntPtr srcDc, ref NativePoint src, int colorKey,
        ref BlendFunction blend, int flags);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, int flags);
}

/// <summary>
/// Bitmap artwork of the AI-control indicator and capture flash,
/// ported from py desktop/control_overlay_art.py and the glow render
/// in desktop/flash_overlay.py: feathered edge glow (no outline),
/// breathing opacity, rounded notice panel with an 8 px edge fade and
/// a blurred aura, a soft cursor aura with an "AI" pill, an expanding
/// click ripple, and a blurred orange-red flash halo.
/// </summary>
internal static class OverlayArt
{
    public const int Border = 56;
    public const int CursorSize = 88;
    public const int RippleSize = 96;
    public const int RippleFrames = 9;
    public const int NoticeGlowPad = 32;
    private const double BreathPeriodSeconds = 3.0;
    private const int BreathMinAlpha = 140;

    public static int BreathOpacity(double elapsed)
    {
        var strength = (1 + Math.Cos(2 * Math.PI * elapsed / BreathPeriodSeconds)) / 2;
        return (int)Math.Round(BreathMinAlpha + (255 - BreathMinAlpha) * strength);
    }

    private static int GlowAlpha(int depth, int extent = Border)
    {
        if (depth >= extent - 1) return 0;
        return (int)Math.Round(240 * Math.Pow(1 - (double)depth / (extent - 1), 1.4));
    }

    /// <summary>Feathered edge strip; corners join at one glow strength.</summary>
    public static Bitmap EdgeBitmap(int width, int height, string side, Color color)
    {
        var extent = Math.Min(Border, side is "top" or "bottom" ? height : width);
        var cornerWidth = Math.Min(extent, width / 2);
        return Render(width, height, (x, y) =>
        {
            int depth;
            if (side is "top" or "bottom")
            {
                depth = side == "top" ? y : height - 1 - y;
                var sideDepth = Math.Min(x, width - 1 - x);
                if (sideDepth < cornerWidth) depth = Math.Min(depth, sideDepth);
            }
            else
            {
                depth = side == "left" ? x : width - 1 - x;
            }
            return Color.FromArgb(GlowAlpha(depth, extent), color);
        });
    }

    /// <summary>Broad cursor aura with no drawn ellipse or sharp contour.</summary>
    public static Bitmap CursorBitmap(Color color)
    {
        var half = (CursorSize - 1) / 2.0;
        var bitmap = Render(CursorSize, CursorSize, (x, y) =>
        {
            var radius = Math.Sqrt((x - half) * (x - half) + (y - half) * (y - half));
            var clearCenter = 1 - Math.Exp(-0.5 * Math.Pow(Math.Max(0, radius - 1) / 5, 2));
            var outerGlow = Math.Exp(-0.5 * Math.Pow(radius / 20, 2));
            var edgeFade = Math.Min(1, Math.Max(0, (half - radius) / 8));
            var alpha = (int)Math.Round(230 * clearCenter * outerGlow * edgeFade);
            return Color.FromArgb(alpha, color);
        });
        // Tag the glow above and right of the hotspot, clear of the arrow body.
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        using var font = new Font("Segoe UI Semibold", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        var textSize = graphics.MeasureString("AI", font);
        var width = (int)Math.Ceiling(textSize.Width) + 12;
        var height = (int)Math.Ceiling(textSize.Height) + 8;
        var left = CursorSize / 2 + 8;
        var bottom = CursorSize / 2 - 8;
        using var pill = RoundedRect(
            new Rectangle(left, bottom - height, width, height), height / 2);
        using var fill = new SolidBrush(Color.FromArgb(255, color));
        graphics.FillPath(fill, pill);
        graphics.DrawString("AI", font, Brushes.White,
            left + 6, bottom - height + 4);
        return bitmap;
    }

    /// <summary>Expanding, fading ring that marks where AI clicked.</summary>
    public static Bitmap RippleFrame(int index, Color color)
    {
        var progress = (index + 1) / (double)RippleFrames;
        var radius = 6 + progress * (RippleSize / 2.0 - 9);
        var alpha = (int)Math.Round(240 * Math.Pow(1 - progress, 0.7));
        var bitmap = new Bitmap(RippleSize, RippleSize, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.FromArgb(alpha, color), 3);
        graphics.DrawEllipse(pen,
            (float)(RippleSize / 2.0 - radius), (float)(RippleSize / 2.0 - radius),
            (float)(2 * radius), (float)(2 * radius));
        return bitmap;
    }

    /// <summary>
    /// Takeover notice panel, or null when the monitor is too narrow.
    /// English wording as before; the py original localizes it.
    /// </summary>
    public static Bitmap? NoticeBitmap(int screenWidth)
    {
        const string titleText = "AI is controlling this computer";
        const string shortcut = "Ctrl + Alt + Shift + Backspace";
        const string hintText = "Press " + shortcut + " to take over";
        var availableWidth = screenWidth - 32;
        if (availableWidth < 200) return null;
        var horizontalPadding = screenWidth >= 640 ? 32 : 20;

        using var measureBitmap = new Bitmap(1, 1);
        using var measure = Graphics.FromImage(measureBitmap);
        Font? titleFont = null, hintFont = null;
        SizeF titleSize = default, hintSize = default;
        float prefixWidth = 0, shortcutWidth = 0, suffixWidth = 0;
        var width = 0;
        for (var hintSizePx = 24; hintSizePx >= 8; hintSizePx--)
        {
            titleFont?.Dispose();
            hintFont?.Dispose();
            titleFont = new Font("Segoe UI Semibold", hintSizePx + 8,
                FontStyle.Regular, GraphicsUnit.Pixel);
            hintFont = new Font("Segoe UI", hintSizePx,
                FontStyle.Regular, GraphicsUnit.Pixel);
            titleSize = measure.MeasureString(titleText, titleFont);
            hintSize = measure.MeasureString(hintText, hintFont);
            prefixWidth = measure.MeasureString("Press ", hintFont).Width;
            shortcutWidth = measure.MeasureString(shortcut, hintFont).Width;
            suffixWidth = measure.MeasureString(" to take over", hintFont).Width;
            var hintWidth = prefixWidth + shortcutWidth + suffixWidth + 16;
            width = (int)Math.Ceiling(Math.Max(titleSize.Width, hintWidth))
                + 2 * horizontalPadding;
            if (width <= availableWidth) break;
            if (hintSizePx == 8)
            {
                titleFont.Dispose();
                hintFont.Dispose();
                return null;
            }
        }
        using var title = titleFont!;
        using var hint = hintFont!;
        var titleHeight = (int)Math.Ceiling(titleSize.Height);
        var hintHeight = (int)Math.Ceiling(hintSize.Height);
        var height = titleHeight + hintHeight + 62;

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        // Panel color with the rounded shape faded through its outer
        // eight pixels, peaking at 80% opacity.
        FillPixels(bitmap, (x, y) =>
        {
            var mask = PanelMask(x, y, width, height, radius: 22);
            return Color.FromArgb((int)Math.Round(mask * 0.8), 8, 42, 88);
        });
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        using var titleBrush = new SolidBrush(Color.FromArgb(248, 251, 255));
        using var hintBrush = new SolidBrush(Color.FromArgb(225, 240, 255));
        graphics.DrawString(titleText, title, titleBrush,
            (width - titleSize.Width) / 2, 18);
        var hintWidthTotal = prefixWidth + shortcutWidth + suffixWidth + 16;
        var hintX = (width - hintWidthTotal) / 2;
        var hintY = 44 + titleHeight;
        var badgeLeft = hintX + prefixWidth;
        using var badge = RoundedRect(new Rectangle(
            (int)badgeLeft, 40 + titleHeight,
            (int)Math.Ceiling(shortcutWidth) + 15, 7 + hintHeight), 6);
        graphics.FillPath(Brushes.Black, badge);
        graphics.DrawString("Press ", hint, hintBrush, hintX, hintY);
        graphics.DrawString(shortcut, hint, Brushes.White, badgeLeft + 8, hintY);
        graphics.DrawString(" to take over", hint, hintBrush,
            badgeLeft + shortcutWidth + 16, hintY);
        return bitmap;
    }

    /// <summary>Blurred aura around the notice panel.</summary>
    public static Bitmap NoticeGlowBitmap(int width, int height, Color color, int pad)
    {
        // The inset contour meets the panel where its eight-pixel fade
        // begins; alpha falls off like the py gaussian blur (radius
        // min(15, pad/2)) outside it and is cut inside, feathered.
        var blur = Math.Min(15, pad / 2.0);
        return Render(width + 2 * pad, height + 2 * pad, (x, y) =>
        {
            var d = RoundedRectDistance(
                x - pad, y - pad, width, height, inset: 8, radius: 14);
            double alpha;
            if (d >= 0)
            {
                alpha = 211 * Math.Exp(-0.5 * Math.Pow(d / blur, 2));
            }
            else
            {
                // Feather the inner cutoff so the halo cannot end as a
                // bright line (py blurs the subtracted shape by 3).
                alpha = 211 * Math.Exp(-0.5 * Math.Pow(d / 3.0, 2)) * 0.5;
            }
            return Color.FromArgb((int)Math.Round(Math.Min(211, alpha)), color);
        });
    }

    /// <summary>
    /// One edge strip of the capture-flash halo: a sharp 8 px ring
    /// (inset 6 inward for full screen, outward around a region) plus
    /// its gaussian-blurred spread (radius 14), as in py
    /// flash_overlay._render_glow_rgba.
    /// </summary>
    public static Bitmap FlashStripBitmap(
        Rectangle strip, Rectangle rect, bool fullScreen)
    {
        var color = Color.FromArgb(0xFF, 0x45, 0x00);
        return Render(strip.Width, strip.Height, (x, y) =>
        {
            var px = strip.X + x;
            var py = strip.Y + y;
            // Signed distance to the rect edge: negative inside.
            var dx = Math.Max(rect.Left - px, px - (rect.Right - 1));
            var dy = Math.Max(rect.Top - py, py - (rect.Bottom - 1));
            double d;
            if (dx <= 0 && dy <= 0)
                d = Math.Max(dx, dy); // inside: distance to nearest edge
            else
                d = Math.Sqrt(Math.Max(dx, 0) * Math.Max(dx, 0)
                    + Math.Max(dy, 0) * Math.Max(dy, 0));
            // Ring band in signed-distance terms.
            double bandNear, bandFar;
            if (fullScreen) { bandNear = -14; bandFar = -6; }
            else { bandNear = 1; bandFar = 8; }
            double alpha;
            if (d >= bandNear && d <= bandFar)
            {
                alpha = 255;
            }
            else
            {
                var outside = d < bandNear ? bandNear - d : d - bandFar;
                alpha = 255 * Math.Exp(-0.5 * Math.Pow(outside / 14.0, 2));
            }
            return Color.FromArgb((int)Math.Round(alpha), color);
        });
    }

    /// <summary>Alpha mask of the rounded panel with its 8 px edge fade.</summary>
    private static int PanelMask(int x, int y, int width, int height, int radius)
    {
        var d = RoundedRectDistance(x, y, width, height, inset: 0, radius);
        // Smoothstep across the outer eight pixels, as py _notice_panel_mask.
        var edge = Math.Min(Math.Min(x, width - 1 - x), Math.Min(y, height - 1 - y));
        var step = Math.Min(8, Math.Max(0, edge)) / 8.0;
        var fade = step * step * (3 - 2 * step);
        // Rounded-corner coverage, softened like the py downsample+blur.
        var corner = Math.Clamp(0.5 - d / 6.0, 0, 1);
        return (int)Math.Round(255 * fade * corner);
    }

    /// <summary>
    /// Signed distance to a rounded rectangle inset inside
    /// (0,0,width,height): negative inside, positive outside.
    /// </summary>
    private static double RoundedRectDistance(
        int x, int y, int width, int height, int inset, int radius)
    {
        var cx = Math.Clamp(x, inset + radius, width - 1 - inset - radius);
        var cy = Math.Clamp(y, inset + radius, height - 1 - inset - radius);
        var outside = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - radius;
        if (outside > 0) return outside;
        var edge = Math.Min(
            Math.Min(x - inset, width - 1 - inset - x),
            Math.Min(y - inset, height - 1 - inset - y));
        return -Math.Min(edge, radius - Math.Sqrt(
            (x - cx) * (x - cx) + (y - cy) * (y - cy)) + edge);
    }

    private static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Bitmap Render(int width, int height, Func<int, int, Color> pixel)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        FillPixels(bitmap, pixel);
        return bitmap;
    }

    private static void FillPixels(Bitmap bitmap, Func<int, int, Color> pixel)
    {
        var data = bitmap.LockBits(
            new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[Math.Abs(data.Stride) * bitmap.Height];
            for (var y = 0; y < bitmap.Height; y++)
            {
                var offset = y * data.Stride;
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var c = pixel(x, y);
                    bytes[offset] = c.B;
                    bytes[offset + 1] = c.G;
                    bytes[offset + 2] = c.R;
                    bytes[offset + 3] = c.A;
                    offset += 4;
                }
            }
            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>Premultiply alpha for UpdateLayeredWindow (AC_SRC_ALPHA).</summary>
    public static Bitmap Premultiplied(Bitmap source)
    {
        var result = new Bitmap(source.Width, source.Height,
            PixelFormat.Format32bppArgb);
        var src = source.LockBits(
            new Rectangle(0, 0, source.Width, source.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dst = result.LockBits(
            new Rectangle(0, 0, result.Width, result.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[Math.Abs(src.Stride) * source.Height];
            Marshal.Copy(src.Scan0, bytes, 0, bytes.Length);
            for (var i = 0; i + 3 < bytes.Length; i += 4)
            {
                var a = bytes[i + 3];
                bytes[i] = (byte)(bytes[i] * a / 255);
                bytes[i + 1] = (byte)(bytes[i + 1] * a / 255);
                bytes[i + 2] = (byte)(bytes[i + 2] * a / 255);
            }
            Marshal.Copy(bytes, 0, dst.Scan0, bytes.Length);
        }
        finally
        {
            source.UnlockBits(src);
            result.UnlockBits(dst);
        }
        source.Dispose();
        return result;
    }
}

/// <summary>
/// AI-control indicator: blue border + banner + cursor ring on every
/// monitor while AI owns the desktop, amber border for consent and amber
/// border+banner while a takeover is pending, click ripple, hidden and
/// acknowledged before capture. Rendering port of
/// py desktop/control_overlay.py and desktop/control_overlay_art.py
/// (feathered edge glow, breathing opacity, rounded notice panel with
/// aura, soft cursor aura, click ripple); state/ack/health semantics:
/// callers wait for an acknowledgement (3 s), a missed ack makes health
/// false until a later state applies, stale generations never re-show.
/// All windows carry WDA_EXCLUDEFROMCAPTURE.
/// </summary>
internal sealed class ControlOverlay
{
    public static readonly Color Blue = Color.FromArgb(45, 145, 255);
    public static readonly Color Amber = Color.FromArgb(255, 170, 55);

    private const double AckTimeoutSeconds = 3.0;
    private const double RippleSeconds = 0.45;

    private readonly object _gate = new();
    private Thread? _thread;
    private Form? _host;
    private readonly ManualResetEventSlim _started = new(false);

    private bool _active;
    private bool _pending;
    private bool _consent;
    private int _suspended;
    private bool _stopping;
    private long _version;
    private long _applied;
    private long _generation = -1;
    private Exception? _error;
    private bool _missedAck;
    private double _heartbeat;
    private bool _idle = true;
    private double _pingAt;
    private (int X, int Y)? _ripple;
    private double _rippleStart;

    // Overlay-thread-only window state.
    private readonly List<OverlayForm> _layers = new();
    private OverlayForm? _ring;
    private OverlayForm? _rippleForm;
    private int _rippleFrame = -1;
    private string _screenSignature = "";
    private double _lastScreenCheck;
    private (bool Amber, bool Active)? _builtMode;
    private bool _wasShown;
    private double _breathStarted;

    private static double Now() => ControlClock.NowSeconds;

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is { IsAlive: true }) return;
            _thread = new Thread(Run)
            {
                Name = "windows-mcp-control-indicator",
                IsBackground = true,
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        if (!_started.Wait(TimeSpan.FromSeconds(3)))
            throw new InvalidOperationException("AI control indicator thread did not start");
        lock (_gate)
        {
            if (_error != null || _thread is not { IsAlive: true })
                throw new InvalidOperationException(
                    "AI control indicator thread failed at startup", _error);
        }
    }

    public void Stop()
    {
        Form? host;
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
            host = _host;
        }
        try
        {
            host?.BeginInvoke(new Action(() =>
            {
                DestroyLayers();
                Application.ExitThread();
            }));
        }
        catch { /* Thread already gone; join below reports it. */ }
        if (_thread is { IsAlive: true } && !_thread.Join(TimeSpan.FromSeconds(3)))
            throw new InvalidOperationException("AI control indicator did not stop");
    }

    /// <summary>
    /// Change desired state and wait for the owner thread to apply it.
    /// Returns false for a stale generation (never applied).
    /// </summary>
    public bool Change(
        bool? active = null, bool? pending = null, bool? consent = null,
        int suspendedDelta = 0, long? generation = null)
    {
        long version;
        bool priorActive, priorPending, priorConsent;
        int priorSuspended;
        lock (_gate)
        {
            if (generation is { } g && g < _generation) return false;
            if (_stopping) throw new InvalidOperationException("AI control indicator is stopping");
            if (_error != null)
                throw new InvalidOperationException("AI control indicator failed", _error);
            if (_thread is not { IsAlive: true })
                throw new InvalidOperationException("AI control indicator stopped");
            priorActive = _active;
            priorPending = _pending;
            priorConsent = _consent;
            priorSuspended = _suspended;
            if (generation is { } gen) _generation = gen;
            if (active is { } a) _active = a;
            if (pending is { } p) _pending = p;
            if (consent is { } c) _consent = c;
            _suspended += suspendedDelta;
            if (_suspended < 0)
            {
                _suspended = 0;
                throw new InvalidOperationException("unbalanced screenshot indicator suspension");
            }
            version = ++_version;
        }
        Wake();
        lock (_gate)
        {
            var deadline = Now() + AckTimeoutSeconds;
            while (_applied < version && !_stopping && _error == null
                   && _thread is { IsAlive: true })
            {
                var remaining = deadline - Now();
                if (remaining <= 0) break;
                Monitor.Wait(_gate, TimeSpan.FromSeconds(Math.Min(remaining, 0.25)));
            }
            if (_applied < version && !_stopping && _error == null
                && _thread is { IsAlive: true })
            {
                // This attempt did not ack, so the caller must not grant a
                // lease. Drop the unacked request if it is still the latest.
                var requestedActive = _active;
                var requestedPending = _pending;
                var requestedGeneration = _generation;
                if (_version == version)
                {
                    _active = priorActive;
                    _pending = priorPending;
                    _consent = priorConsent;
                    _suspended = priorSuspended;
                    _version++;
                }
                _missedAck = true;
                Monitor.PulseAll(_gate);
                throw new InvalidOperationException(
                    "AI control indicator did not acknowledge state change " +
                    $"(active={requestedActive}, pending={requestedPending}, " +
                    $"generation={requestedGeneration}, version={version})");
            }
            if (_stopping) throw new InvalidOperationException("AI control indicator is stopping");
            if (_error != null)
                throw new InvalidOperationException("AI control indicator failed", _error);
            if (_applied >= version) _missedAck = false;
            return true;
        }
    }

    public void Ripple(int x, int y)
    {
        lock (_gate)
        {
            _ripple = (x, y);
            _rippleStart = Now();
        }
        Wake();
    }

    /// <summary>
    /// Reject an alive but stalled window owner after one second. A
    /// drawing owner beats at the refresh rate; a parked owner proves
    /// liveness by answering a ping within a second. A missed ack stays
    /// unhealthy until a later state applies.
    /// </summary>
    public bool IsHealthy()
    {
        lock (_gate)
        {
            if (_thread is not { IsAlive: true } || _stopping || _error != null || _missedAck)
                return false;
            var idle = _idle; // Read before the beat, as in the original.
            var now = Now();
            var beat = _heartbeat;
            if (now - beat is >= 0 and <= 1.0) return true;
            if (!idle) return false;
            if (_pingAt <= beat)
            {
                _pingAt = now;
                WakeLocked();
                return true;
            }
            return now - _pingAt is >= 0 and <= 1.0;
        }
    }

    private void Wake()
    {
        lock (_gate) WakeLocked();
    }

    private void WakeLocked()
    {
        Monitor.PulseAll(_gate);
        try { _host?.BeginInvoke(new Action(Apply)); }
        catch { /* Owner thread gone; health/ack paths report it. */ }
    }

    private void Run()
    {
        try
        {
            _host = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                Size = new Size(1, 1),
                Location = new Point(-32000, -32000),
            };
            _ = _host.Handle; // Create the handle so BeginInvoke works.
            var timer = new System.Windows.Forms.Timer { Interval = 50 };
            timer.Tick += (_, _) => Apply();
            timer.Start();
            lock (_gate)
            {
                _heartbeat = Now();
                _idle = false;
            }
            _started.Set();
            Application.Run();
            timer.Stop();
        }
        catch (Exception exc)
        {
            lock (_gate)
            {
                _error ??= exc;
                Monitor.PulseAll(_gate);
            }
            _started.Set();
        }
        finally
        {
            lock (_gate) Monitor.PulseAll(_gate);
        }
    }

    // Runs only on the overlay thread (timer / BeginInvoke).
    private void Apply()
    {
        try
        {
            bool active, pending, consent;
            int suspended;
            long version;
            (int X, int Y)? ripple;
            double rippleStart;
            lock (_gate)
            {
                active = _active;
                pending = _pending;
                consent = _consent;
                suspended = _suspended;
                version = _version;
                ripple = _ripple;
                rippleStart = _rippleStart;
                _heartbeat = Now();
                _idle = false;
            }

            var now = Now();
            // A consent prompt shows amber edges alone; its dialog explains
            // them. Pending takeover keeps the banner but turns amber and
            // stops cursor following.
            var shown = (active || consent) && suspended == 0;
            var amber = pending || !active;
            var mode = (amber, active);

            if (now - _lastScreenCheck >= 0.5)
            {
                _lastScreenCheck = now;
                var signature = string.Join(";",
                    Screen.AllScreens.Select(s => s.Bounds.ToString()));
                if (signature != _screenSignature)
                {
                    _screenSignature = signature;
                    _builtMode = null;
                }
            }

            if (shown)
            {
                if (!_wasShown) _breathStarted = now;
                if (_builtMode != mode)
                {
                    RebuildLayers(amber, active);
                    _builtMode = mode;
                }
                var opacity = OverlayArt.BreathOpacity(now - _breathStarted);
                foreach (var layer in _layers)
                {
                    if (layer.Breathes) layer.SetOpacity(opacity);
                    layer.ShowTopmost();
                }
                if (_ring != null)
                {
                    if (!amber)
                    {
                        _ring.SetOpacity(opacity);
                        if (ControlWin32.GetCursorPos(out var pt))
                            _ring.MoveTo(new Point(
                                pt.X - OverlayArt.CursorSize / 2,
                                pt.Y - OverlayArt.CursorSize / 2));
                        _ring.ShowTopmost();
                    }
                    else
                    {
                        _ring.Hide();
                    }
                }
            }
            else
            {
                foreach (var layer in _layers) layer.Hide();
                _ring?.Hide();
            }
            _wasShown = shown;

            if (_rippleForm != null)
            {
                var elapsed = now - rippleStart;
                var frame = ripple == null
                    ? -1
                    : (int)(elapsed / RippleSeconds * OverlayArt.RippleFrames);
                if (ripple is { } point && shown && !amber
                    && frame is >= 0 and < OverlayArt.RippleFrames)
                {
                    if (_rippleFrame != frame)
                    {
                        _rippleFrame = frame;
                        _rippleForm.SetBitmap(
                            OverlayArt.RippleFrame(frame, Blue),
                            new Point(point.X - OverlayArt.RippleSize / 2,
                                point.Y - OverlayArt.RippleSize / 2));
                    }
                    _rippleForm.ShowTopmost();
                }
                else
                {
                    _rippleForm.Hide();
                    _rippleFrame = -1;
                    if (ripple != null && elapsed >= RippleSeconds)
                        lock (_gate) _ripple = null;
                }
            }

            lock (_gate)
            {
                if (version > _applied) _applied = version;
                _heartbeat = Now();
                _idle = !shown;
                Monitor.PulseAll(_gate);
            }
        }
        catch (Exception exc)
        {
            lock (_gate)
            {
                _error ??= exc;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void RebuildLayers(bool amber, bool active)
    {
        DestroyLayers();
        var color = amber ? Amber : Blue;
        foreach (var screen in Screen.AllScreens)
        {
            var bounds = screen.Bounds;
            var border = Math.Min(OverlayArt.Border,
                Math.Min(bounds.Width / 2, bounds.Height / 2));
            if (border <= 0) continue;
            var strips = new[]
            {
                (bounds.X, bounds.Y, bounds.Width, border, "top"),
                (bounds.X, bounds.Bottom - border, bounds.Width, border, "bottom"),
                // The horizontal bitmaps include corner glow, leaving
                // these vertical strips separate so corners are not
                // blended twice.
                (bounds.X, bounds.Y + border, border,
                    bounds.Height - 2 * border, "left"),
                (bounds.Right - border, bounds.Y + border, border,
                    bounds.Height - 2 * border, "right"),
            };
            foreach (var (x, y, w, h, side) in strips)
            {
                if (w <= 0 || h <= 0) continue;
                var layer = new OverlayForm();
                layer.SetBitmap(OverlayArt.EdgeBitmap(w, h, side, color),
                    new Point(x, y));
                _layers.Add(layer);
            }

            var notice = active ? OverlayArt.NoticeBitmap(bounds.Width) : null;
            if (notice != null)
            {
                // Narrow monitors retain the aura without letting its
                // window spill onto a neighbor.
                var glowPad = Math.Min(OverlayArt.NoticeGlowPad,
                    (bounds.Width - notice.Width) / 2);
                if (bounds.Height > border + notice.Height + 2 * glowPad)
                {
                    var noticeX = bounds.X + (bounds.Width - notice.Width) / 2;
                    var noticeY = bounds.Y + border + glowPad;
                    var glow = new OverlayForm();
                    glow.SetBitmap(
                        OverlayArt.NoticeGlowBitmap(
                            notice.Width, notice.Height, color, glowPad),
                        new Point(noticeX - glowPad, noticeY - glowPad));
                    _layers.Add(glow);
                    var panel = new OverlayForm { Breathes = false };
                    panel.SetBitmap(notice, new Point(noticeX, noticeY));
                    _layers.Add(panel);
                }
                else
                {
                    notice.Dispose();
                }
            }
        }
        _ring = new OverlayForm();
        var cursor = ControlWin32.GetCursorPos(out var pt)
            ? new Point(pt.X, pt.Y) : new Point(0, 0);
        _ring.SetBitmap(OverlayArt.CursorBitmap(color), new Point(
            cursor.X - OverlayArt.CursorSize / 2,
            cursor.Y - OverlayArt.CursorSize / 2));
        _rippleForm = new OverlayForm();
        _rippleFrame = -1;
    }

    private void DestroyLayers()
    {
        foreach (var layer in _layers) layer.Dispose();
        _layers.Clear();
        _ring?.Dispose();
        _ring = null;
        _rippleForm?.Dispose();
        _rippleForm = null;
    }
}

/// <summary>Monotonic seconds shared by the control area.</summary>
internal static class ControlClock
{
    private static readonly long Start = System.Diagnostics.Stopwatch.GetTimestamp();

    public static double NowSeconds =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - Start)
        / (double)System.Diagnostics.Stopwatch.Frequency;
}

/// <summary>
/// Brief orange-red glow around the captured area for ~3.5 s after a
/// screenshot (port of py desktop/flash_overlay.py: sharp ring plus gaussian
/// glow, faded by constant alpha).
/// Disabled by WINDOWS_MCP_DISABLE_FLASH=1/true/yes/on. A new flash
/// cancels the previous one; capture cancels and waits for all flash
/// windows to close so a flash never appears in a captured image.
/// </summary>
internal static class CaptureFlash
{
    private static readonly object Gate = new();
    private static readonly HashSet<FlashRun> All = new();
    private static FlashRun? _active;

    private sealed class FlashRun
    {
        public readonly ManualResetEventSlim Stop = new(false);
        public readonly ManualResetEventSlim Closed = new(false);
    }

    public static bool Disabled
    {
        get
        {
            var value = (Environment.GetEnvironmentVariable("WINDOWS_MCP_DISABLE_FLASH") ?? "")
                .Trim().ToLowerInvariant();
            return value is "1" or "true" or "yes" or "on";
        }
    }

    public static bool CancelActive(double timeoutSeconds = 0.25)
    {
        FlashRun[] runs;
        lock (Gate)
        {
            runs = All.ToArray();
            _active = null;
        }
        foreach (var run in runs) run.Stop.Set();
        var deadline = ControlClock.NowSeconds + timeoutSeconds;
        return runs.All(run =>
            run.Closed.Wait(TimeSpan.FromSeconds(
                Math.Max(0, deadline - ControlClock.NowSeconds))));
    }

    public static void Show(Rectangle? captureRect = null)
    {
        if (Disabled) return;
        Rectangle[] rects;
        bool fullScreen;
        try
        {
            if (captureRect is { } rect)
            {
                rects = new[] { rect };
                fullScreen = false;
            }
            else
            {
                rects = Screen.AllScreens.Select(s => s.Bounds).ToArray();
                fullScreen = true;
            }
        }
        catch
        {
            return;
        }
        rects = rects.Where(r => r.Width > 0 && r.Height > 0).Distinct().ToArray();
        if (rects.Length == 0) return;

        var run = new FlashRun();
        FlashRun? previous;
        lock (Gate)
        {
            previous = _active;
            _active = run;
            All.Add(run);
        }
        previous?.Stop.Set();
        var thread = new Thread(() => Run(rects, fullScreen, run))
        {
            Name = "windows-mcp-flash",
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
        }
        catch
        {
            lock (Gate)
            {
                All.Remove(run);
                if (_active == run) _active = null;
            }
            run.Closed.Set();
            throw;
        }
    }

    private static double Intensity(double t, bool fullScreen)
    {
        if (fullScreen) return 1.0 - Math.Abs(2 * t - 1);
        if (t < 0.15) return t / 0.15;
        if (t < 0.65) return 1.0;
        return Math.Max(0, 1.0 - (t - 0.65) / 0.35);
    }

    private static void Run(Rectangle[] rects, bool fullScreen, FlashRun run)
    {
        var forms = new List<OverlayForm>();
        try
        {
            foreach (var rect in rects)
            {
                // Glow strips reach 56 px from the rect edge (py
                // _STRIP_THICKNESS); top/bottom strips span the full
                // width so corners are drawn once.
                var outer = fullScreen
                    ? rect
                    : Rectangle.Inflate(rect, 56, 56);
                var strip = Math.Min(56, outer.Height / 2);
                var strips = new[]
                {
                    new Rectangle(outer.X, outer.Y, outer.Width, strip),
                    new Rectangle(outer.X, outer.Bottom - strip, outer.Width, strip),
                    new Rectangle(outer.X, outer.Y + strip, strip,
                        outer.Height - 2 * strip),
                    new Rectangle(outer.Right - strip, outer.Y + strip, strip,
                        outer.Height - 2 * strip),
                };
                foreach (var s in strips)
                {
                    if (s.Width <= 0 || s.Height <= 0) continue;
                    var form = new OverlayForm(excludeFromCapture: false);
                    form.SetBitmap(
                        OverlayArt.FlashStripBitmap(s, rect, fullScreen),
                        s.Location);
                    form.SetOpacity(0);
                    forms.Add(form);
                    form.ShowTopmost();
                }
            }
            var started = ControlClock.NowSeconds;
            while (!run.Stop.IsSet)
            {
                var elapsedMs = (ControlClock.NowSeconds - started) * 1000;
                if (elapsedMs >= 3500) break;
                var opacity = (int)Math.Round(
                    255 * Intensity(elapsedMs / 3500.0, fullScreen));
                foreach (var form in forms) form.SetOpacity(opacity);
                Application.DoEvents();
                run.Stop.Wait(TimeSpan.FromMilliseconds(30));
            }
        }
        catch
        {
            // A failed flash must never fail the screenshot that asked for it.
        }
        finally
        {
            foreach (var form in forms)
            {
                try { form.Dispose(); } catch { }
            }
            lock (Gate)
            {
                All.Remove(run);
                if (_active == run) _active = null;
            }
            run.Closed.Set();
        }
    }
}
