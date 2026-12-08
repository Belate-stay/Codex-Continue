using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace CodexContinue;

/// <summary>App settings persisted to %LOCALAPPDATA%\CodexContinue\settings.json.</summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = "system";   // system | light | dark
    public string Language { get; set; } = "system"; // system | zh | en
    string _accent = "blue";
    public string Accent
    {
        get => _accent;
        set => _accent = value is "blue" or "black" or "green" or "gray" or "pink" or "system" ? value : "blue";
    }
    public bool Transparency { get; set; }

    /// <summary>Multi-conversation continuation tasks (up to 3 slots).</summary>
    public List<ContinueTask> Tasks { get; set; } = new();

    int _reconnectScanSeconds = 300;
    int _idleScanSeconds = 300;
    int _runningScanSeconds = 60;
    string _logMode = "session";

    public int ReconnectScanSeconds
    {
        get => _reconnectScanSeconds;
        set => _reconnectScanSeconds = value is 60 or 180 or 300 or 600 or 1800 ? value : 300;
    }

    public int IdleScanSeconds
    {
        get => _idleScanSeconds;
        set => _idleScanSeconds = value is 60 or 180 or 300 or 600 or 1800 ? value : 300;
    }

    public int RunningScanSeconds
    {
        get => _runningScanSeconds;
        set => _runningScanSeconds = value is 0 or 30 or 60 or 180 or 300 ? value : 60;
    }

    /// <summary>Log persistence mode: "session" (单次即清, default) or "persistent" (本地长存).</summary>
    public string LogMode
    {
        get => _logMode;
        set => _logMode = value is "persistent" or "session" ? value : "session";
    }

    // Realtime keeps polling, with a short pause between requests instead of a busy loop.
    public TimeSpan GetScanInterval(bool running) =>
        TimeSpan.FromSeconds(running ? Math.Max(1, RunningScanSeconds) : IdleScanSeconds);

    public TimeSpan GetReconnectInterval() => TimeSpan.FromSeconds(ReconnectScanSeconds);

    internal static string? FilePathOverride { get; set; }
    static string DirPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexContinue");
    static string FilePath => FilePathOverride ?? Path.Combine(DirPath, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            string path = FilePath;
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
                loaded.Tasks ??= new();
                foreach (var task in loaded.Tasks) task.Normalize();
                return loaded;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            string path = FilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public ThemeMode ToThemeMode() => Theme switch
    {
        "light" => ThemeMode.Light,
        "dark" => ThemeMode.Dark,
        _ => ThemeMode.System,
    };

    public Loc.Lang ToLang() => Language switch
    {
        "zh" => Loc.Lang.Zh,
        "en" => Loc.Lang.En,
        _ => Loc.Lang.System,
    };
}
