using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace TrayPulse;

internal enum Metric { Cpu, Memory, Disk, Network, Gpu, Space }

internal sealed class Settings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "TrayPulse";
    private static readonly string LocalDataPath =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string DirectoryPath = Path.Combine(LocalDataPath, "TrayPulse");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "settings.json");
    private static readonly string LegacyFilePath = Path.Combine(LocalDataPath, "PulsoPC", "settings.json");

    public HashSet<Metric> Pinned { get; set; } = [Metric.Cpu, Metric.Memory, Metric.Disk];
    public int IntervalSeconds { get; set; } = 1;

    public static Settings Load()
    {
        try
        {
            var path = File.Exists(FilePath) ? FilePath : LegacyFilePath;
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new();
            settings.Pinned ??= [Metric.Cpu, Metric.Memory, Metric.Disk];
            settings.Pinned.RemoveWhere(metric => !Enum.IsDefined(metric));
            if (settings.IntervalSeconds is not (1 or 2 or 5)) settings.IntervalSeconds = 1;
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        var tempPath = FilePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(this));
        File.Move(tempPath, FilePath, overwrite: true);
    }

    private static string StartupCommand =>
        $"\"{Environment.ProcessPath}\" --background";

    public static bool StartsWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(RunName) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(RunName, StartupCommand);
        else
            key.DeleteValue(RunName, throwOnMissingValue: false);
    }
}
