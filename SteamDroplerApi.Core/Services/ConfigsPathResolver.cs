namespace SteamDroplerApi.Core.Services;

public static class ConfigsPathResolver
{
    public const string EnvironmentVariableName = "STEAMDROPLER_CONFIGS_PATH";

    public static string GetConfigsRoot()
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return "Configs";
    }
}
