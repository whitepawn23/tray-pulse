using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace TrayPulse;

internal sealed class MetricCard : INotifyPropertyChanged
{
    private const int HistoryLength = 60;
    private const double ChartWidth = 256;
    private const double ChartHeight = 64;
    private const double SampleSpacing = ChartWidth / HistoryLength;
    public static SolidColorBrush Mint { get; } = MakeBrush("#71EACA");
    private static readonly SolidColorBrush UploadAccent = MakeBrush("#FF967D");
    private static readonly Brush NetworkUploadFill = MakeGradient(UploadAccent.Color);
    private readonly Queue<(double? Primary, double? Secondary)> history = new();
    private bool pinned;

    public Metric Metric { get; }
    public string Name { get; }
    public string TrayName { get; }
    public string PinLabel => $"Show {TrayName} in the system tray";
    public bool IsNetwork => Metric == Metric.Network;
    public Brush Accent { get; }
    public Brush ChartFill { get; }
    public Brush UploadStroke => UploadAccent;
    public Brush UploadFill => NetworkUploadFill;
    public Geometry Symbol { get; }
    public Reading Reading { get; private set; } = Reading.Waiting();
    public ChartPlot Plot { get; private set; } = new(Geometry.Empty, Geometry.Empty, Geometry.Empty, Geometry.Empty);

    public bool Pinned
    {
        get => pinned;
        set
        {
            if (pinned == value) return;
            pinned = value;
            PropertyChanged?.Invoke(this, new(nameof(Pinned)));
        }
    }

    private MetricCard(Metric metric, string name, string trayName, SolidColorBrush accent, string symbol)
    {
        Metric = metric;
        Name = name;
        TrayName = trayName;
        Accent = accent;
        ChartFill = metric == Metric.Disk ? accent : MakeGradient(accent.Color, reverse: IsNetwork);
        Symbol = Geometry.Parse(symbol);
        Symbol.Freeze();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static MetricCard[] Create() =>
    [
        new(Metric.Cpu, "Processor", "CPU", Mint,
            "M5,5 H19 V19 H5 Z M9,9 H15 V15 H9 Z M8,2 V5 M16,2 V5 M8,19 V22 M16,19 V22 M2,8 H5 M2,16 H5 M19,8 H22 M19,16 H22"),
        new(Metric.Memory, "Memory", "Memory (RAM)", MakeBrush("#A4BAFF"),
            "M2,7 H22 V17 H2 Z M6,10 V14 M10,10 V14 M14,10 V14 M18,10 V14 M6,17 V20 M12,17 V20 M18,17 V20"),
        new(Metric.Disk, "Disk Activity", "Disk Activity", MakeBrush("#FFC086"),
            "M5,5 H19 L22,15 V19 H2 V15 Z M2,15 H22 M17,17 H19"),
        new(Metric.Network, "Network Traffic", "Network", MakeBrush("#71D7FA"),
            "M8,20 V4 M4,8 L8,4 L12,8 M16,4 V20 M12,16 L16,20 L20,16"),
        new(Metric.Gpu, "Graphics", "GPU", MakeBrush("#DFACFF"),
            "M3,6 H21 V17 H3 Z M3,17 V20 M8,17 H17 M8,9 L6,12 L8,14 M16,9 L18,12 L16,14 M13,9 L11,14"),
        new(Metric.Space, "System Storage", "System Storage", MakeBrush("#E4EB92"),
            "M12,3 A9,9 0 1 1 3,12 H12 Z M3,8 A8,8 0 0 1 8,3 V8 Z")
    ];

    public void Record(Reading reading)
    {
        Reading = reading;
        history.Enqueue((reading.Trend, reading.SecondaryTrend));
        if (history.Count > HistoryLength) history.Dequeue();
        PropertyChanged?.Invoke(this, new(nameof(Reading)));
    }

    public (int Upload, int Download) NetworkTrayLevels()
    {
        // Both directions share the same recent scale, with a floor to keep idle noise small.
        var scale = Math.Max(64 * 1024, NetworkPeak());
        return (Level(Reading.SecondaryTrend), Level(Reading.Trend));

        int Level(double? rate) => (int)Math.Ceiling(6 * Math.Clamp(rate.GetValueOrDefault() / scale, 0, 1));
    }

    private double NetworkPeak()
    {
        var peak = 0d;
        foreach (var (download, upload) in history)
            peak = Math.Max(peak, Math.Max(download.GetValueOrDefault(), upload.GetValueOrDefault()));
        return peak;
    }

    public void Refresh()
    {
        var primary = history.Select(sample => sample.Primary).ToArray();
        if (IsNetwork)
        {
            var secondary = history.Select(sample => sample.Secondary).ToArray();
            var ceiling = Math.Max(1, NetworkPeak());
            var download = DrawArea(primary, ceiling, ChartHeight / 2, -(ChartHeight / 2 - 3));
            var upload = DrawArea(secondary, ceiling, ChartHeight / 2, ChartHeight / 2 - 3);
            Plot = new(download.Line, download.Area, upload.Line, upload.Area);
        }
        else if (Metric == Metric.Disk)
        {
            Plot = new(Geometry.Empty, DrawBars(primary), Geometry.Empty, Geometry.Empty);
        }
        else
        {
            var plot = DrawArea(primary, 100, ChartHeight - 2, ChartHeight - 6);
            Plot = new(plot.Line, plot.Area, Geometry.Empty, Geometry.Empty);
        }

        PropertyChanged?.Invoke(this, new(nameof(Plot)));
    }

    private static (Geometry Line, Geometry Area) DrawArea(double?[] samples, double ceiling, double baseline, double height)
    {
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var edge = line.Open())
        using (var fill = area.Open())
        {
            for (var index = 0; index < samples.Length; index++)
            {
                if (samples[index] is not { } first) continue;

                var point = ToPoint(index, first);
                edge.BeginFigure(point, false, false);
                fill.BeginFigure(new Point(point.X, baseline), true, true);
                fill.LineTo(point, false, false);
                while (index + 1 < samples.Length && samples[index + 1] is { } next)
                {
                    point = ToPoint(++index, next);
                    edge.LineTo(point, true, false);
                    fill.LineTo(point, false, false);
                }
                fill.LineTo(new Point(point.X, baseline), false, false);
            }
        }
        line.Freeze();
        area.Freeze();
        return (line, area);

        Point ToPoint(int index, double value) =>
            new(SampleX(index, samples.Length), baseline - Math.Clamp(value / ceiling, 0, 1) * height);
    }

    private static Geometry DrawBars(double?[] samples)
    {
        var bars = new StreamGeometry();
        using (var drawing = bars.Open())
        {
            for (var index = 0; index < samples.Length; index++)
            {
                if (samples[index] is not { } value) continue;

                var left = SampleX(index, samples.Length) - 1.35;
                var right = left + 2.7;
                var floor = ChartHeight - 2;
                var top = floor - Math.Max(1, (ChartHeight - 6) * value / 100);
                drawing.BeginFigure(new Point(left, floor), true, true);
                drawing.LineTo(new Point(left, top), false, false);
                drawing.LineTo(new Point(right, top), false, false);
                drawing.LineTo(new Point(right, floor), false, false);
            }
        }
        bars.Freeze();
        return bars;
    }

    private static double SampleX(int index, int count) =>
        ChartWidth - (count - index - 0.5) * SampleSpacing;

    private static SolidColorBrush MakeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Brush MakeGradient(Color color, bool reverse = false)
    {
        var gradient = new LinearGradientBrush(
            Color.FromArgb(100, color.R, color.G, color.B), Color.FromArgb(10, color.R, color.G, color.B),
            new Point(0, reverse ? 1 : 0), new Point(0, reverse ? 0 : 1));
        gradient.Freeze();
        return gradient;
    }
}

internal readonly record struct ChartPlot(Geometry Line, Geometry Area, Geometry UploadLine, Geometry UploadArea);
