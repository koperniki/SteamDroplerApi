using Microsoft.AspNetCore.SignalR;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Core.Services;

namespace SteamDroplerApi;

public sealed class BotHostBridge(
    ILogger<BotHostBridge> logger,
    IServiceProvider serviceProvider,
    MainConfigService mainConfigService,
    AccountConfigService accountConfigService,
    DropService dropService,
    SteamDescriptionService descriptionService,
    DashboardStateService dashboardStateService,
    IHubContext<UiHub, IUiHubClient> uiHub)
    : IBotHostCallbacks
{
    private WorkerService GetWorkerService() => serviceProvider.GetRequiredService<WorkerService>();

    public async Task OnStatusChangedAsync(Account account, BotStatus status)
    {
        account.Status = status;
        if (status is BotStatus.Starting or BotStatus.Connecting or BotStatus.LoggingIn or BotStatus.CheckingGames or BotStatus.TryDrop or BotStatus.Idle or BotStatus.DropOnceAndStop)
        {
            account.CurrentError = null;
        }

        await BroadcastAccountAsync(account).ConfigureAwait(false);
    }

    public async Task OnWorkerLogAsync(Account account, string line)
    {
        if (!string.IsNullOrEmpty(line))
        {
            dashboardStateService.AppendWorkerLog(account.Name, line);
            await uiHub.Clients.Group(UiHub.GetLogGroupName(account.Name))
                .WorkerLog(account.Name, line)
                .ConfigureAwait(false);
        }
    }

    public async Task OnPlaysAsync(Account account)
    {
        logger.LogInformation("Account {account}: logged in and started idling games.", account.Name);
        account.IsPlaying = true;
        account.Status = BotStatus.Idle;
        account.CurrentError = null;
        await BroadcastAccountAsync(account).ConfigureAwait(false);
    }

    public async Task OnItemDroppedAsync(Account account, string resultItemJson)
    {
        var records = await dropService.StoreDropResult(account, resultItemJson).ConfigureAwait(false);
        foreach (var record in records)
        {
            var (accountCount, totalCount) = dashboardStateService.RecordNewDrop(account.Name, record);
            await uiHub.Clients.All.DropAdded(account.Name, record, accountCount, totalCount).ConfigureAwait(false);
        }

        if (records.Count > 0)
        {
            await BroadcastAccountAsync(account).ConfigureAwait(false);
        }
    }

    public async Task OnGetOwnedGamesAsync(Account account)
    {
        account.Status = BotStatus.CheckingGames;
        account.CurrentError = null;
        logger.LogInformation("Account {account}: checking which configured games are owned...", account.Name);
        await BroadcastAccountAsync(account).ConfigureAwait(false);
    }

    public async Task OnUpdateOwnedAppsAsync(Account account, List<uint> owned, List<uint> notOwned)
    {
        var idsToDrop = mainConfigService.MainConfig!.DropConfig.Select(t => t.GameId).Distinct().ToList();
        var willDrop = idsToDrop.Intersect(owned).ToList();
        var notOwnedFromConfig = idsToDrop.Intersect(notOwned).ToList();

        if (willDrop.Count > 0)
        {
            logger.LogInformation("Account {account}: games available for drop ({count}): {games}",
                account.Name, willDrop.Count, FormatGames(willDrop));
        }
        else
        {
            logger.LogWarning("Account {account}: none of the configured games are owned on this account, nothing to drop.",
                account.Name);
        }

        if (notOwnedFromConfig.Count > 0)
        {
            logger.LogInformation("Account {account}: games not owned on this account, skipping ({count}): {games}",
                account.Name, notOwnedFromConfig.Count, FormatGames(notOwnedFromConfig));
        }

        account.RunConfig.OwnedApps = owned;
        account.RunConfig.NotOwnedApps = notOwned;
        account.RunConfig.ForceCheckOwnedApps = false;
        await accountConfigService.SaveRunAccountConfig(account).ConfigureAwait(false);
        await BroadcastAccountAsync(account).ConfigureAwait(false);
    }

    public async Task OnSaveAsync(Account account)
    {
        account.RunConfig.UpdateTime = DateTime.UtcNow;
        await accountConfigService.SaveRunAccountConfig(account).ConfigureAwait(false);
        await BroadcastAccountAsync(account).ConfigureAwait(false);
    }

    public async Task OnCompletedAsync(string workerId, Account account)
    {
        var workerService = GetWorkerService();
        account.Status = BotStatus.DropOnceAndStop;
        account.CurrentError = null;
        account.IsPlaying = false;
        logger.LogInformation("Account {account}: single drop pass completed (DropOnceAndStop), stopping worker.", account.Name);
        workerService.MarkCompleted(workerId);
        await BroadcastAccountAsync(account).ConfigureAwait(false);
        _ = Task.Run(() => workerService.CleanupCompleted(workerId));
    }

    public async Task OnDisconnectedAsync(string workerId, Account account, string? reason)
    {
        var workerService = GetWorkerService();
        if (workerService.IsCompleted(workerId) || !account.Config.IdleEnable)
        {
            return;
        }

        var sessionId = workerService.GetActiveSessionId(workerId);
        var displayReason = string.IsNullOrWhiteSpace(reason) ? "unknown reason" : reason;
        account.Status = BotStatus.Disconnected;
        account.IsPlaying = false;
        logger.LogInformation("Account {account}: disconnected from Steam ({reason}), scheduling restart.",
            account.Name, displayReason);
        await BroadcastAccountAsync(account).ConfigureAwait(false);
        _ = Task.Run(() => workerService.Reload(workerId, sessionId));
    }

    public async Task OnLoginWithErrorAsync(string workerId, Account account, string error)
    {
        var workerService = GetWorkerService();
        var sessionId = workerService.GetActiveSessionId(workerId);
        account.RunConfig.LoginErrorReason = error;
        account.RunConfig.LastLoginErrorTime = DateTime.UtcNow;
        account.Status = BotStatus.Error;
        account.CurrentError = error;
        account.IsPlaying = false;
        logger.LogWarning("Account {account}: login failed — {exception} (retry after cooldown)", account.Name, error);
        await OnSaveAsync(account).ConfigureAwait(false);
        _ = Task.Run(() => workerService.Reload(workerId, sessionId));
    }

    public async Task OnExitWithErrorAsync(string workerId, Account account, string error)
    {
        var workerService = GetWorkerService();
        var sessionId = workerService.GetActiveSessionId(workerId);
        account.RunConfig.ErrorReason = error;
        account.RunConfig.LastErrorTime = DateTime.UtcNow;
        account.Status = BotStatus.Error;
        account.CurrentError = error;
        account.IsPlaying = false;
        logger.LogWarning("Account {account}: runtime error — {exception}", account.Name, error);
        await OnSaveAsync(account).ConfigureAwait(false);
        _ = Task.Run(() => workerService.Reload(workerId, sessionId));
    }

    private Task BroadcastAccountAsync(Account account)
    {
        var dto = dashboardStateService.BuildAccountDto(account);
        return uiHub.Clients.All.AccountUpdated(dto);
    }

    private string FormatGames(IEnumerable<uint> appIds)
    {
        var apps = descriptionService.SteamDescriptions?.Apps;
        return string.Join(", ", appIds.Select(id =>
            apps != null && apps.TryGetValue(id, out var desc) && !string.IsNullOrWhiteSpace(desc.Name)
                ? $"{id} ({desc.Name})"
                : id.ToString()));
    }
}
