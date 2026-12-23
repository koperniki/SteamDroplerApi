using System.Net;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core;

public interface IBotHostCallbacks
{
    Task OnStatusChangedAsync(Account account, BotStatus status);
    Task OnWorkerLogAsync(Account account, string line);
    Task OnPlaysAsync(Account account);
    Task OnItemDroppedAsync(Account account, string resultItemJson);
    Task OnGetOwnedGamesAsync(Account account);
    Task OnUpdateOwnedAppsAsync(Account account, List<uint> owned, List<uint> notOwned);
    Task OnSaveAsync(Account account);
    Task OnCompletedAsync(string workerId, Account account);
    Task OnDisconnectedAsync(string workerId, Account account, string? reason);
    Task OnLoginWithErrorAsync(string workerId, Account account, string error);
    Task OnExitWithErrorAsync(string workerId, Account account, string error);
}

public interface IBotSession : IAsyncDisposable
{
    string SessionId { get; }
    Account Account { get; }
    Task RunTask { get; }

    Task AddAppsAsync(List<uint> appIds);
    Task AddPackageAsync(uint packageId);
    void UpdateDropConfig(List<DropConfig> dropConfig);
    Task StopAsync();
}

public interface IBotSessionFactory
{
    IBotSession CreateAndStart(
        string workerId,
        Account account,
        int serverRecordMod,
        MainConfig mainConfig,
        IBotHostCallbacks callbacks,
        IWebProxy? proxy = null);
}
