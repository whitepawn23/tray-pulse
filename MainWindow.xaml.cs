using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TrayPulse;

public partial class MainWindow : Window
{
    private readonly Settings settings = Settings.Load();
    private readonly MetricCard[] cards = MetricCard.Create();
    private readonly CancellationTokenSource stop = new();
    private readonly TrayIcons tray;
    private readonly Size panelSize;
    private int interval;
    private bool ready;
    private bool exiting;
    private bool hasReadings;
    private bool trayAvailable = true;
    private string? lastError;

    public MainWindow()
    {
        InitializeComponent();
        panelSize = new Size(Width, Height);
        MachineName.Text = Environment.MachineName;
        foreach (var card in cards)
        {
            card.Pinned = settings.Pinned.Contains(card.Metric);
            card.PropertyChanged += CardChanged;
        }
        Cards.ItemsSource = cards;
        interval = settings.IntervalSeconds;
        (interval switch { 2 => RateTwo, 5 => RateFive, _ => RateOne }).IsChecked = true;
        try
        {
            Startup.IsChecked = Settings.StartsWithWindows();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            Startup.IsEnabled = false;
            lastError = "TrayPulse couldn't read the Windows startup setting.";
        }

        tray = new TrayIcons(Open, Exit);
        ready = true;
    }

    internal void Start(bool background)
    {
        SyncTray();
        if (!background || !trayAvailable) Open();
        _ = Task.Run(() => SampleAsync(stop.Token));
    }

    private async Task SampleAsync(CancellationToken cancellation)
    {
        using var sampler = new SystemSampler();
        try
        {
            while (true)
            {
                var sample = sampler.Sample();
                await Dispatcher.InvokeAsync(() => Receive(sample), DispatcherPriority.Background, cancellation);
                await Task.Delay(TimeSpan.FromSeconds(Volatile.Read(ref interval)), cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Shutdown can cancel either the sample dispatch or the interval.
        }
    }

    private void Receive(Reading[] sample)
    {
        for (var index = 0; index < cards.Length; index++) cards[index].Record(sample[index]);
        if (IsVisible && WindowState != WindowState.Minimized)
            foreach (var card in cards) card.Refresh();
        if (!hasReadings)
        {
            hasReadings = true;
            LiveStatus.Text = "LIVE";
        }
        SyncTray();
    }

    private void CardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MetricCard.Pinned) || sender is not MetricCard card) return;
        if (card.Pinned) settings.Pinned.Add(card.Metric);
        else settings.Pinned.Remove(card.Metric);
        Save();
        SyncTray();
    }

    private void SyncTray()
    {
        trayAvailable = tray.Sync(cards);
        var count = settings.Pinned.Count;
        TrayCount.Text = count switch
        {
            0 => "No metrics selected",
            1 => "1 metric selected",
            _ => $"{count} metrics selected"
        };
        ShowWarning();
    }

    private void ShowWarning()
    {
        var message = lastError;
        if (message is null && !trayAvailable)
            message = "Windows is still registering some tray icons. TrayPulse will retry.";
        if (message is null && tray.PlacementFailed)
            message = "Some indicators may be hidden. In Windows taskbar settings, check Other system tray icons.";
        Warning.Text = message;
        Warning.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Save()
    {
        try
        {
            settings.Save();
            lastError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lastError = "This setting applies to the current session. TrayPulse couldn't save it.";
        }
        ShowWarning();
    }

    private void RateChecked(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not RadioButton { Tag: string value } || !int.TryParse(value, out var seconds)) return;
        Volatile.Write(ref interval, seconds);
        settings.IntervalSeconds = seconds;
        Save();
    }

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try
        {
            Settings.SetStartup(Startup.IsChecked == true);
            lastError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            ready = false;
            Startup.IsChecked = !(Startup.IsChecked == true);
            ready = true;
            lastError = "TrayPulse couldn't change the Windows startup setting.";
        }
        ShowWarning();
    }

    internal void Open()
    {
        if (exiting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (hasReadings)
            foreach (var card in cards) card.Refresh();
        SyncTray();
        Activate();
    }

    internal void Exit()
    {
        if (exiting) return;
        exiting = true;
        stop.Cancel();
        tray.Dispose();
        Application.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (exiting) return;
        e.Cancel = true;
        HidePanel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var enabled = 1;
        var caption = 0x262524;
        var text = 0xF0F3F4;
        DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)); // immersive dark mode
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int)); // caption color
        DwmSetWindowAttribute(handle, 36, ref text, sizeof(int)); // text color
        HwndSource.FromHwnd(handle)?.AddHook(WindowLayoutMessage);
        FitToMonitor(handle);
    }

    private IntPtr WindowLayoutMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Refit after a monitor move, DPI change, or work area change.
        if (message is 0x0232 or 0x02E0 or 0x001A or 0x007E)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FitToMonitor(handle));
        return IntPtr.Zero;
    }

    private void FitToMonitor(IntPtr handle)
    {
        if (!DesktopMonitor.TryGet(handle, out var info)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        Width = Math.Min(panelSize.Width, info.Work.Width / dpi.DpiScaleX);
        Height = Math.Min(panelSize.Height, info.Work.Height / dpi.DpiScaleY);
    }

    private void HidePanel()
    {
        if (trayAvailable) Hide();
        else ShowWarning();
    }

    private void HideClick(object sender, RoutedEventArgs e) => HidePanel();

    private void ExitClick(object sender, RoutedEventArgs e) => Exit();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        HidePanel();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
