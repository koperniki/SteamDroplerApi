namespace SteamDroplerApi.Core.Models;

public enum BotStatus
{
    Disabled,
    Starting,
    Connecting,
    LoggingIn,
    CheckingGames,
    TryDrop,
    Idle,
    DropOnceAndStop,
    Error,
    Disconnected
}
