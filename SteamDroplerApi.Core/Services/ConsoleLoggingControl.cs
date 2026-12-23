namespace SteamDroplerApi.Core.Services;

public sealed class ConsoleLoggingControl(Action<bool> setConsoleLoggingEnabled)
{
    public void SetEnabled(bool enabled) => setConsoleLoggingEnabled(enabled);
}
