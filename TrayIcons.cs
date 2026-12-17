using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace TrayPulse;

internal sealed class TrayIcons : IDisposable
{
    private const int CallbackMessage = 0x8001;
    private const uint Add = 0, Modify = 1, Delete = 2, SetFocus = 3, SetVersion = 4;
    private const uint IdentifyByGuid = 0x20;
    private const uint ShowStandardTooltip = 0x80;
    private const int MaxPlacementAttempts = 4;
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private static readonly Typeface Numbers = new(new FontFamily("Segoe UI"), FontStyles.Normal,
        FontWeights.Bold, FontStretches.Normal);
    private const string PersonalizationKey =
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string PlacementKey = @"Control Panel\NotifyIconSettings";
    private static readonly Brush DarkTrack = new SolidColorBrush(Color.FromRgb(63, 77, 94));
    private static readonly Brush LightTrack = new SolidColorBrush(Color.FromRgb(172, 182, 197));
    private static readonly Brush NetworkUpload = new SolidColorBrush(Color.FromRgb(255, 113, 113));
    private readonly HwndSource window;
    private readonly Dictionary<int, (TrayGlyph Glyph, string Tip, int Size, bool LightTheme)> active = [];
    private readonly Dictionary<int, Guid> identifiers = [];
    private readonly Dictionary<int, string> placementKeys = [];
    private readonly Dictionary<int, int> placementAttempts = [];
    private readonly Action openPanel;
    private readonly Action exit;
    private bool showingMenu;

    public bool PlacementFailed => placementAttempts.ContainsValue(0);

    public TrayIcons(Action openPanel, Action exit)
    {
        this.openPanel = openPanel;
        this.exit = exit;
        window = new HwndSource(new HwndSourceParameters("TrayPulse")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP keeps this hidden window top-level.
            ExtendedWindowStyle = 0x80, // WS_EX_TOOLWINDOW
            Width = 1,
            Height = 1
        });
        window.AddHook(WindowMessage);
    }

    public bool Sync(IReadOnlyList<MetricCard> cards)
    {
        var dpi = DesktopMonitor.GetDpiForWindow(FindWindow("Shell_TrayWnd", null));
        var size = dpi == 0 ? 16 : GetSystemMetricsForDpi(49, dpi); // SM_CXSMICON
        if (size <= 0) size = 16;
        var lightTheme = Registry.GetValue(PersonalizationKey, "SystemUsesLightTheme", 1) is not 0;
        var success = true;
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            var id = index + 1;
            if (!card.Pinned)
            {
                Remove(id);
                continue;
            }

            var reading = card.Reading;
            var glyph = CreateGlyph(card);
            var tip = card.IsNetwork && reading.HasTrafficRates
                ? $"Network · TrayPulse\nUpload {reading.UploadRate}\nDownload {reading.DownloadRate}"
                : $"{card.TrayName} · TrayPulse\n{reading.Value} {reading.Unit}\n{reading.Detail}";
            success &= SyncIndicator(id, card, glyph, tip, size, lightTheme);
        }
        return success;
    }

    private bool SyncIndicator(int id, MetricCard card, TrayGlyph glyph, string tip, int size, bool lightTheme)
    {
        if (!Update(id, card, glyph, tip, size, lightTheme)) return false;
        if (!placementAttempts.TryGetValue(id, out var attempts) || attempts == 0)
            return true;

        // Explorer can create the preference after it has accepted the icon.
        if (PlaceByClock(id)) placementAttempts.Remove(id);
        else placementAttempts[id] = attempts - 1;
        return true;
    }

    private static TrayGlyph CreateGlyph(MetricCard card)
    {
        var reading = card.Reading;
        var level = reading.Level is { } percentage ? (int)Math.Round(percentage / 5) : -1;
        return card.Metric switch
        {
            Metric.Cpu or Metric.Disk or Metric.Space => new(Number: reading.Value, Level: level),
            Metric.Network => new(Network: card.NetworkTrayLevels()),
            _ => new(Level: level)
        };
    }

    private bool PlaceByClock(int id)
    {
        try
        {
            using var entry = OpenPlacement(id);
            if (entry is null) return false;

            if (entry.GetValue("IsPromoted") is not 1)
                entry.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private RegistryKey? OpenPlacement(int id)
    {
        if (!active.ContainsKey(id) || !identifiers.TryGetValue(id, out var guid)) return null;
        using var root = Registry.CurrentUser.OpenSubKey(PlacementKey);
        if (root is null) return null;

        if (placementKeys.TryGetValue(id, out var cachedName))
        {
            var entry = root.OpenSubKey(cachedName, writable: true);
            if (entry is not null && IsOwnEntry(entry, guid)) return entry;
            entry?.Dispose();
            placementKeys.Remove(id);
        }

        foreach (var name in root.GetSubKeyNames())
        {
            using var candidate = root.OpenSubKey(name);
            if (candidate is null || !IsOwnEntry(candidate, guid)) continue;

            placementKeys[id] = name;
            var entry = root.OpenSubKey(name, writable: true);
            if (entry is not null && IsOwnEntry(entry, guid)) return entry;
            entry?.Dispose();
            break;
        }
        return null;
    }

    // The GUID already incorporates the executable path. Explorer may store the path
    // using a known-folder identifier instead of an absolute path.
    private static bool IsOwnEntry(RegistryKey entry, Guid guid) =>
        Guid.TryParse(entry.GetValue("IconGuid") as string, out var identity) && identity == guid;

    private bool Update(int id, MetricCard card, TrayGlyph glyph, string tip, int size, bool lightTheme)
    {
        var state = (glyph, tip, size, lightTheme);
        if (active.TryGetValue(id, out var previous) && previous == state) return true;

        var data = IconData(id);
        var hadIcon = active.ContainsKey(id);
        var redraw = !hadIcon || previous.Glyph != glyph ||
            previous.Size != size || previous.LightTheme != lightTheme;
        data.Flags |= ShowStandardTooltip | 4; // NIF_TIP
        data.Tooltip = tip.Length <= 127 ? tip : tip[..127];
        if (redraw)
        {
            data.Icon = DrawIcon(card, glyph, size, lightTheme);
            if (data.Icon == IntPtr.Zero) return false;
            data.Flags |= 2; // NIF_ICON
        }

        try
        {
            if (hadIcon && ShellNotifyIcon(Modify, ref data))
            {
                active[id] = state;
                return true;
            }

            active.Remove(id);
            // Explorer may have restarted before delivering TaskbarCreated.
            if (data.Icon == IntPtr.Zero)
            {
                data.Icon = DrawIcon(card, glyph, size, lightTheme);
                if (data.Icon == IntPtr.Zero) return false;
                data.Flags |= 2;
            }

            data.Flags |= 1; // NIF_MESSAGE
            data.Callback = CallbackMessage;
            if (!ShellNotifyIcon(Add, ref data)) return false;

            data.Version = 4;
            if (!ShellNotifyIcon(SetVersion, ref data))
            {
                ShellNotifyIcon(Delete, ref data);
                return false;
            }
            active[id] = state;
            placementAttempts[id] = MaxPlacementAttempts;
            return true;
        }
        finally
        {
            if (data.Icon != IntPtr.Zero) DestroyIcon(data.Icon);
        }
    }

    private NotifyIconData IconData(int id)
    {
        if (!identifiers.TryGetValue(id, out var guid))
        {
            // Explorer binds a tray GUID to its executable path.
            var identity = $"TrayPulse.Tray.{id}|{Environment.ProcessPath?.ToUpperInvariant()}";
            guid = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
            identifiers.Add(id, guid);
        }

        return new()
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = window.Handle,
            Id = (uint)id,
            Flags = IdentifyByGuid,
            Guid = guid,
            Tooltip = "",
            Info = "",
            InfoTitle = ""
        };
    }

    private void Remove(int id)
    {
        placementAttempts.Remove(id);
        if (!active.Remove(id)) return;
        var data = IconData(id);
        ShellNotifyIcon(Delete, ref data);
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == TaskbarCreated)
        {
            active.Clear();
            placementKeys.Clear();
            placementAttempts.Clear();
            return IntPtr.Zero;
        }
        if (message != CallbackMessage) return IntPtr.Zero;

        var notification = lParam.ToInt64() & 0xffff;
        var id = (int)((lParam.ToInt64() >> 16) & 0xffff);
        if (notification is 0x400 or 0x401) // NIN_SELECT / NIN_KEYSELECT
        {
            if (!showingMenu) openPanel();
        }
        else if (notification == 0x7b && !showingMenu) // WM_CONTEXTMENU
        {
            var x = unchecked((short)wParam.ToInt64());
            var y = unchecked((short)(wParam.ToInt64() >> 16));
            ShowMenu(id, x, y);
        }

        handled = true;
        return IntPtr.Zero;
    }

    private void ShowMenu(int id, int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        showingMenu = true;
        uint command;
        try
        {
            AppendMenu(menu, 0, 1, "Open TrayPulse");
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 2, "Exit TrayPulse");
            SetForegroundWindow(window.Handle);
            command = TrackPopupMenu(menu, 0x182, x, y, 0, window.Handle, IntPtr.Zero);
            PostMessage(window.Handle, 0, IntPtr.Zero, IntPtr.Zero);
            if (command == 0 && active.ContainsKey(id))
            {
                var data = IconData(id);
                ShellNotifyIcon(SetFocus, ref data);
            }
        }
        finally
        {
            showingMenu = false;
            DestroyMenu(menu);
        }

        switch (command)
        {
            case 1: openPanel(); break;
            case 2: exit(); break;
        }
    }

    private static void DrawMemoryRing(DrawingContext drawing, int level, Brush accent, Brush track)
    {
        const double center = 8;
        const double radius = 6.45;
        const double thickness = 2.3;
        var midpoint = new Point(center, center);
        drawing.DrawEllipse(null, new Pen(track, thickness), midpoint, radius, radius);
        if (level <= 0) return;

        var stroke = new Pen(accent, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (level == 20)
        {
            drawing.DrawEllipse(null, stroke, midpoint, radius, radius);
            return;
        }

        var angle = level * Math.Tau / 20;
        var end = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(new Point(center, center - radius), false, false);
            context.ArcTo(end, new Size(radius, radius), 0, level > 10, SweepDirection.Clockwise, true, false);
        }
        drawing.DrawGeometry(null, stroke, arc);
    }

    private static void DrawNumericReading(DrawingContext drawing, string value, int level, double scale,
        Brush foreground, Brush accent, Brush trackBrush)
    {
        const double canvasSize = 16;
        const double numberAreaHeight = 13.5;
        var track = new Rect(1, 13.75, 14, 2);

        // Fit the visible glyphs instead of the font's line box, which includes unused space.
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Numbers, canvasSize, foreground, scale);
        var glyphs = text.BuildGeometry(new Point());
        var bounds = glyphs.Bounds;
        var scaleY = Math.Min(12 / bounds.Height, 1.3 * 14.5 / bounds.Width);
        var scaleX = Math.Min(scaleY, 14.5 / bounds.Width);
        var offsetX = (canvasSize - bounds.Width * scaleX) / 2 - bounds.Left * scaleX;
        var offsetY = (numberAreaHeight - bounds.Height * scaleY) / 2 - bounds.Top * scaleY;
        drawing.PushTransform(new MatrixTransform(scaleX, 0, 0, scaleY, offsetX, offsetY));
        drawing.DrawGeometry(foreground, null, glyphs);
        drawing.Pop();

        drawing.DrawRoundedRectangle(trackBrush, null, track, 0.9, 0.9);
        if (level >= 0) track.Width = Math.Max(2, track.Width * level / 20);
        drawing.DrawRoundedRectangle(accent, null, track, 0.9, 0.9);
    }

    private static void DrawNetworkRow(DrawingContext drawing, double center, bool upload, int level, Brush color, Brush track)
    {
        var stroke = new Pen(color, 1.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        var direction = upload ? -1 : 1;
        var tip = new Point(3.4, center + 1.55 * direction);
        drawing.DrawLine(stroke, new Point(1.1, center - 1.55 * direction), tip);
        drawing.DrawLine(stroke, new Point(5.7, center - 1.55 * direction), tip);

        for (var index = 0; index < 3; index++)
        {
            var segment = new Rect(7.75 + index * 2.55, center - 1.7, 1.95, 3.4);
            drawing.DrawRoundedRectangle(track, null, segment, 0.35, 0.35);
            var fill = Math.Clamp((level - index * 2) / 2d, 0, 1);
            if (fill > 0)
            {
                segment.Width *= fill;
                drawing.DrawRoundedRectangle(color, null, segment, 0.35, 0.35);
            }
        }
    }

    private static void DrawGpuMeter(DrawingContext drawing, int level, Brush accent, Brush track, Brush foreground)
    {
        var tick = new Pen(foreground, 0.9);
        drawing.PushOpacity(0.5);
        for (var index = 0; index < 5; index++)
        {
            var y = 13.2 - index * 3.1;
            drawing.DrawLine(tick, new Point(13, y + 1.05), new Point(15, y + 1.05));
        }
        drawing.Pop();

        for (var index = 0; index < 5; index++)
        {
            var y = 13.2 - index * 3.1;
            var engaged = Math.Clamp((level - index * 4) / 4d, 0, 1);
            drawing.DrawRoundedRectangle(track, null, new Rect(2, y, 9, 2.1), 0.6, 0.6);
            if (engaged > 0)
                drawing.DrawRoundedRectangle(accent, null, new Rect(2, y, 9 * engaged, 2.1), 0.6, 0.6);
        }
    }

    private static Brush AdjustAccent(Brush accent, bool lightTheme)
    {
        if (!lightTheme || accent is not SolidColorBrush colorBrush) return accent;
        var tint = colorBrush.Color;
        return new SolidColorBrush(Color.FromRgb((byte)(tint.R * 0.45), (byte)(tint.G * 0.45), (byte)(tint.B * 0.45)));
    }

    private static BitmapSource RenderIcon(MetricCard card, TrayGlyph glyph, int size, bool lightTheme)
    {
        var foreground = lightTheme ? Brushes.Black : Brushes.White;
        var track = lightTheme ? LightTrack : DarkTrack;
        var accent = AdjustAccent(card.Accent, lightTheme);

        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var scale = size / 16d;
            drawing.PushTransform(new ScaleTransform(scale, scale));
            switch (card.Metric)
            {
                case Metric.Cpu:
                case Metric.Disk:
                case Metric.Space:
                    DrawNumericReading(drawing, glyph.Number ?? "—", glyph.Level, scale, foreground, accent, track);
                    break;
                case Metric.Memory:
                    DrawMemoryRing(drawing, glyph.Level, accent, track);
                    break;
                case Metric.Network:
                    DrawNetworkRow(drawing, 4, true, glyph.Network.Upload, AdjustAccent(NetworkUpload, lightTheme), track);
                    DrawNetworkRow(drawing, 12, false, glyph.Network.Download, accent, track);
                    break;
                case Metric.Gpu:
                    DrawGpuMeter(drawing, glyph.Level, accent, track, foreground);
                    break;
            }
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static IntPtr DrawIcon(MetricCard card, TrayGlyph glyph, int size, bool lightTheme)
    {
        var bitmap = RenderIcon(card, glyph, size, lightTheme);
        var pixels = new byte[size * size * 4];
        bitmap.CopyPixels(pixels, size * 4, 0);

        var header = new BitmapHeader { Size = 40, Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var color = CreateDIBSection(IntPtr.Zero, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero) return IntPtr.Zero;
        var mask = CreateBitmap(size, size, 1, 1, new byte[((size + 15) / 16 * 2) * size]);
        try
        {
            if (mask == IntPtr.Zero) return IntPtr.Zero;
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            var icon = new IconInfo { IsIcon = true, Color = color, Mask = mask };
            return CreateIconIndirect(ref icon);
        }
        finally
        {
            DeleteObject(color);
            if (mask != IntPtr.Zero) DeleteObject(mask);
        }
    }

    public void Dispose()
    {
        foreach (var id in active.Keys.ToArray()) Remove(id);
        window.Dispose();
    }

    private readonly record struct TrayGlyph(
        string? Number = null,
        int Level = -1,
        (int Upload, int Download) Network = default);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tooltip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool IsIcon;
        public uint XHotspot, YHotspot;
        public IntPtr Mask, Color;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string text);

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr window, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo info);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr device, ref BitmapHeader header, uint colors, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte[] pixels);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
