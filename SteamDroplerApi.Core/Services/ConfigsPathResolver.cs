namespace SteamDroplerApi.Core.Services;

public static class ConfigsPathResolver
{
    public const string EnvironmentVariableName = "STEAMDROPLER_CONFIGS_PATH";

    public static string GetConfigsRoot()
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var baseDirConfigs = Path.Combine(AppContext.BaseDirectory, "Configs");
        if (File.Exists(Path.Combine(baseDirConfigs, "MainConfig.json")))
        {
            return baseDirConfigs;
        }

        var cwdConfigs = Path.Combine(Directory.GetCurrentDirectory(), "Configs");
        if (File.Exists(Path.Combine(cwdConfigs, "MainConfig.json")))
        {
            return cwdConfigs;
        }

        if (Directory.Exists(baseDirConfigs))
        {
            return baseDirConfigs;
        }

        if (Directory.Exists(cwdConfigs))
        {
            return cwdConfigs;
        }

        return baseDirConfigs;
    }

    public static string GetLogsRoot()
    {
        var configsRoot = GetConfigsRoot();
        var parent = Directory.GetParent(configsRoot)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            return Path.Combine(parent, "logs");
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }
}
