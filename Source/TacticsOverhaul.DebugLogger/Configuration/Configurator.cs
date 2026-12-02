using Reloaded.Mod.Interfaces;

namespace TacticsOverhaul.DebugLogger.Configuration;

public sealed class Configurator : IConfiguratorV3
{
    public string? ModFolder { get; private set; }
    public string? ConfigFolder { get; private set; }

    private Config? _config;

    public Configurator()
    {
    }

    public Configurator(string configDirectory)
    {
        ConfigFolder = configDirectory;
    }

    public void SetModDirectory(string modDirectory) => ModFolder = modDirectory;

    public void SetConfigDirectory(string configDirectory) => ConfigFolder = configDirectory;

    public void SetContext(in ConfiguratorContext context)
    {
        // Context accepted; standard JSON configuration is handled below.
    }

    public void Migrate(string oldDirectory, string newDirectory)
    {
        string oldPath = Path.Combine(oldDirectory, "Config.json");
        string newPath = Path.Combine(newDirectory, "Config.json");
        if (File.Exists(oldPath) && !File.Exists(newPath))
        {
            Directory.CreateDirectory(newDirectory);
            File.Copy(oldPath, newPath);
        }
    }

    public IConfigurable[] GetConfigurations()
    {
        return new IConfigurable[] { GetConfig() };
    }

    public Config GetConfig()
    {
        if (_config != null)
            return _config;

        string dir = ConfigFolder ?? ModFolder ?? AppContext.BaseDirectory;
        string path = Path.Combine(dir, "Config.json");
        _config = Config.Load(path);
        return _config;
    }

    public bool TryRunCustomConfiguration() => false;
}
