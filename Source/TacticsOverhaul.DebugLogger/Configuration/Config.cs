using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reloaded.Mod.Interfaces;

namespace TacticsOverhaul.DebugLogger.Configuration;

public sealed class Config : IUpdatableConfigurable, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    [DisplayName("Enable Debug Logging")]
    [Description("Log turn-by-turn party AI decisions (actor, tactic, HP/SP, threat level, reason, and chosen skill/action) to the Reloaded-II console.")]
    [DefaultValue(false)]
    public bool EnableDebugLogging { get; set; } = false;

    [DisplayName("Save Logs to File")]
    [Description("When Debug Logging is enabled, also append logs to TacticsOverhaul_Debug.log inside the Tactics Overhaul mod folder.")]
    [DefaultValue(true)]
    public bool LogToFile { get; set; } = true;

    [JsonIgnore]
    [Browsable(false)]
    public string ConfigName { get; set; } = "Default Config";

    [JsonIgnore]
    [Browsable(false)]
    public string? FilePath { get; private set; }

    [JsonIgnore]
    [Browsable(false)]
    public Action? Save { get; set; }

    public event Action<IUpdatableConfigurable>? ConfigurationUpdated;

    private FileSystemWatcher? _watcher;
    private readonly object _reloadLock = new();

    public static Config Load(string filePath)
    {
        Config config;
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                config = JsonSerializer.Deserialize<Config>(json, SerializerOptions) ?? new Config();
            }
            else
            {
                config = new Config();
            }
        }
        catch
        {
            config = new Config();
        }

        config.FilePath = filePath;
        config.Save = config.SaveToDisk;
        if (!File.Exists(filePath))
        {
            config.SaveToDisk();
        }
        config.StartWatcher(filePath);
        return config;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    public void SaveToDisk()
    {
        if (string.IsNullOrEmpty(FilePath))
            return;

        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(this, SerializerOptions);
        File.WriteAllText(FilePath, json);
    }

    private void StartWatcher(string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            string fileName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName))
                return;

            Directory.CreateDirectory(dir);
            _watcher?.Dispose();
            _watcher = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnConfigFileChanged;
            _watcher.Created += OnConfigFileChanged;
            _watcher.Renamed += OnConfigFileChanged;
        }
        catch
        {
            // Watching config is best-effort; never fail mod load.
        }
    }

    private void OnConfigFileChanged(object sender, FileSystemEventArgs e)
    {
        if (string.IsNullOrEmpty(FilePath))
            return;

        lock (_reloadLock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!File.Exists(FilePath))
                        return;

                    string json = File.ReadAllText(FilePath);
                    var updated = JsonSerializer.Deserialize<Config>(json, SerializerOptions);
                    if (updated != null)
                    {
                        bool changed = updated.EnableDebugLogging != EnableDebugLogging || updated.LogToFile != LogToFile;
                        EnableDebugLogging = updated.EnableDebugLogging;
                        LogToFile = updated.LogToFile;
                        if (changed)
                        {
                            ConfigurationUpdated?.Invoke(this);
                        }
                    }
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(40);
                }
                catch
                {
                    return;
                }
            }
        }
    }
}
