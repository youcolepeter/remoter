using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoterClient3.Core;

/// <summary>本机客户端设置（画面清晰度/码率档位）。</summary>
public sealed class AppSettings
{
    [JsonPropertyName("videoPreset")] public int VideoPreset { get; set; } = 2;

    [JsonIgnore]
    private static string SettingsPath
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable("REMOTER_CLIENT3_SETTINGS");
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Remoter",
                "client3",
                "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path))
            {
                return new AppSettings();
            }
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
        }
        catch (Exception error)
        {
            Util.LogError(error);
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            var path = SettingsPath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error)
        {
            Util.LogError(error);
        }
    }

    /// <summary>档位 → 采集最大宽度 / JPEG 质量 / 目标码率（kbps）。</summary>
    public static (int maxWidth, int quality, int targetKbps) VideoProfile(int preset) =>
        preset switch
        {
            0 => (1280, 60, 1500),
            1 => (1600, 75, 3000),
            2 => (1920, 88, 6000),
            3 => (2560, 92, 12000),
            _ => (3840, 95, 30000),
        };

    public static string PresetName(int preset) => preset switch
    {
        0 => "流畅",
        1 => "均衡",
        2 => "高清",
        3 => "超清",
        _ => "极致",
    };
}
