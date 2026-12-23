using Microsoft.AspNetCore.SignalR;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Core.Services;

namespace SteamDroplerApi;

public class WorkerHub(
    ILogger<WorkerHub> logger,
    WorkerService workerService,
    MainConfigService mainConfigService,
    AccountConfigService accountConfigService,
    DropService dropService,
    SteamDescriptionService descriptionService,
    DashboardStateService dashboardStateService,
    IHubContext<UiHub, IUiHubClient> uiHub)
    : Hub<IWorkerHub>
{
    private static int _serverRecordMod = 1;

    public override async Task OnConnectedAsync()
    {
        var workerId = GetWorkerId();
        if (workerId == null)
        {
            return;
        }

        await workerService.WorkerConnected(workerId, Context.ConnectionId);
        var account = await GetAccount();
        if (account != null)
        {
            account.Status = BotStatus.Starting;
            account.CurrentError = null;
            await BroadcastAccountAsync(account);

            await Task.Delay(1_000);
            logger.LogInformation("Account {account}: starting worker...", account.Name);
            await Clients.Client(Context.ConnectionId)
                .Start(GetServerRecordMod(), account, mainConfigService.MainConfig!);
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var workerId = GetWorkerId();
        var account = await GetAccount();
        if (workerId != null && account != null)
        {
            if (!account.Config.IdleEnable)
            {
                account.Status = BotStatus.Disabled;
                account.IsPlaying = false;
                account.CurrentError = null;
                await BroadcastAccountAsync(account);
                return;
            }

            if (workerService.IsCompleted(workerId))
            {
                account.Status = BotStatus.DropOnceAndStop;
                account.CurrentError = null;
                await BroadcastAccountAsync(account);
                logger.LogInformation("Account {account}: worker stopped after completing drop.", account.Name);
                await workerService.CleanupCompleted(workerId);
                return;
            }

            if (account.Status != BotStatus.Error)
            {
                account.Status = BotStatus.Disconnected;
            }

            account.IsPlaying = false;
            await BroadcastAccountAsync(account);
            logger.LogWarning("Account {account}: worker connection closed unexpectedly, scheduling restart.", account.Name);
            await workerService.Reload(workerId, Context.ConnectionId);
        }
    }

    public async Task UpdateStatus(BotStatus status)
    {
        var account = await GetAccount();
        if (account != null)
        {
            account.Status = status;
            if (status is BotStatus.Starting or BotStatus.Connecting or BotStatus.LoggingIn or BotStatus.CheckingGames or BotStatus.TryDrop or BotStatus.Idle or BotStatus.DropOnceAndStop)
            {
                account.CurrentError = null;
            }

            await BroadcastAccountAsync(account);
        }
    }

    public async Task WorkerLog(string line)
    {
        var account = await GetAccount();
        if (account != null && !string.IsNullOrEmpty(line))
        {
            dashboardStateService.AppendWorkerLog(account.Name, line);
            await uiHub.Clients.Group(UiHub.GetLogGroupName(account.Name)).WorkerLog(account.Name, line);
        }
    }

    public async Task Completed()
    {
        var workerId = GetWorkerId();
        var account = await GetAccount();
        if (workerId != null && account != null)
        {
            account.Status = BotStatus.DropOnceAndStop;
            account.CurrentError = null;
            account.IsPlaying = false;
            logger.LogInformation("Account {account}: single drop pass completed (DropOnceAndStop), stopping worker.", account.Name);
            workerService.MarkCompleted(workerId);
            await BroadcastAccountAsync(account);
        }
    }

    public async Task Plays()
    {
        var account = await GetAccount();
        if (account != null)
        {
            logger.LogInformation("Account {account}: logged in and started idling games.", account.Name);
            account.IsPlaying = true;
            account.Status = BotStatus.Idle;
            account.CurrentError = null;
            await BroadcastAccountAsync(account);
        }
    }

    public async Task ItemDropped(string resultItemJson)
    {
        var account = await GetAccount();
        if (account != null)
        {
            var records = await dropService.StoreDropResult(account, resultItemJson);
            foreach (var record in records)
            {
                var (accountCount, totalCount) = dashboardStateService.RecordNewDrop(account.Name, record);
                await uiHub.Clients.All.DropAdded(account.Name, record, accountCount, totalCount);
            }

            if (records.Count > 0)
            {
                await BroadcastAccountAsync(account);
            }
        }
    }

    public async Task ExitWithError(string eMessage)
    {
        var workerId = GetWorkerId();
        var account = await GetAccount();
        if (workerId != null && account != null)
        {
            account.RunConfig.ErrorReason = eMessage;
            account.RunConfig.LastErrorTime = DateTime.UtcNow;
            account.Status = BotStatus.Error;
            account.CurrentError = eMessage;
            account.IsPlaying = false;
            logger.LogWarning("Account {account}: runtime error — {exception}", account.Name, eMessage);
            await Save(account);
            await BroadcastAccountAsync(account);
            var connectionId = Context.ConnectionId;
            await Clients.Client(connectionId).Stop();
            _ = Task.Run(() => workerService.Reload(workerId, connectionId));
        }
    }

    public async Task LoginWithError(string eMessage)
    {
        var workerId = GetWorkerId();
        var account = await GetAccount();
        if (workerId != null && account != null)
        {
            account.RunConfig.LoginErrorReason = eMessage;
            account.RunConfig.LastLoginErrorTime = DateTime.UtcNow;
            account.Status = BotStatus.Error;
            account.CurrentError = eMessage;
            account.IsPlaying = false;
            logger.LogWarning("Account {account}: login failed — {exception} (retry after cooldown)", account.Name, eMessage);
            await Save(account);
            await BroadcastAccountAsync(account);
            var connectionId = Context.ConnectionId;
            await Clients.Client(connectionId).Stop();
            _ = Task.Run(() => workerService.Reload(workerId, connectionId));
        }
    }

    public async Task Disconnected(string? reason = null)
    {
        var workerId = GetWorkerId();
        var account = await GetAccount();
        if (workerId != null && account != null)
        {
            if (workerService.IsCompleted(workerId) || !account.Config.IdleEnable)
            {
                return;
            }

            var displayReason = string.IsNullOrWhiteSpace(reason) ? "unknown reason" : reason;
            account.Status = BotStatus.Disconnected;
            account.IsPlaying = false;
            logger.LogInformation("Account {account}: disconnected from Steam ({reason}), scheduling restart.",
                account.Name, displayReason);
            await BroadcastAccountAsync(account);
            var connectionId = Context.ConnectionId;
            await Clients.Client(connectionId).Stop();
            _ = Task.Run(() => workerService.Reload(workerId, connectionId));
        }
    }

    public async Task GetOwnedGames()
    {
        var account = await GetAccount();
        if (account != null)
        {
            account.Status = BotStatus.CheckingGames;
            account.CurrentError = null;
            logger.LogInformation("Account {account}: checking which configured games are owned...", account.Name);
            await BroadcastAccountAsync(account);
        }
    }

    public async Task UpdateOwnedApps(List<uint> owned, List<uint> notOwned)
    {
        var account = await GetAccount();
        if (account != null)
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
            await accountConfigService.SaveRunAccountConfig(account);
            await BroadcastAccountAsync(account);
        }
    }

    public async Task Save(Account newAccountData)
    {
        var account = await GetAccount();
        if (account != null)
        {
            account.RunConfig.UpdateTime = DateTime.UtcNow;
            account.RunConfig.SteamId = newAccountData.RunConfig.SteamId;
            account.RunConfig.Token = newAccountData.RunConfig.Token;
            account.RunConfig.AccessToken = newAccountData.RunConfig.AccessToken;
            account.RunConfig.GuardData = newAccountData.RunConfig.GuardData;
            account.RunConfig.LastLoginErrorTime = newAccountData.RunConfig.LastLoginErrorTime;
            account.RunConfig.LoginErrorReason = newAccountData.RunConfig.LoginErrorReason;
            account.RunConfig.LastErrorTime = newAccountData.RunConfig.LastErrorTime;
            account.RunConfig.ErrorReason = newAccountData.RunConfig.ErrorReason;
            account.RunConfig.PackagesToAdd = newAccountData.RunConfig.PackagesToAdd;
            account.RunConfig.AppsToAdd = newAccountData.RunConfig.AppsToAdd;

            await accountConfigService.SaveRunAccountConfig(account);
            await BroadcastAccountAsync(account);
        }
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

    private string? GetWorkerId()
    {
        var workerHeader = Context.GetHttpContext()?.Request?.Headers?.Where(t => t.Key == "workerId").ToList();
        return workerHeader?.Any() == true ? workerHeader.First().Value.First() : null;
    }

    private async Task<Account?> GetAccount()
    {
        var workerId = GetWorkerId();
        if (workerId == null)
        {
            return null;
        }

        return await workerService.GetAccount(workerId);
    }

    private static int GetServerRecordMod()
    {
        var next = Interlocked.Increment(ref _serverRecordMod) & int.MaxValue;
        return next == 0 ? 1 : next;
    }
}
