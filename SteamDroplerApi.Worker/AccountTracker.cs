using Serilog;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Worker;

public class AccountTracker(string workerId, Account account, IBotHostCallbacks callbacks, ILogger logger)
{
    public Account Account { get; } = account;

    public async Task LoginWithError(string eMessage)
    {
        await SafeExecute(() => callbacks.OnLoginWithErrorAsync(workerId, Account, eMessage)).ConfigureAwait(false);
    }

    public async Task ExitWithError(string eMessage)
    {
        await SafeExecute(() => callbacks.OnExitWithErrorAsync(workerId, Account, eMessage)).ConfigureAwait(false);
    }

    public async Task TokenExpired()
    {
        Account.RunConfig.Token = null;
        Account.RunConfig.AccessToken = null;
        await Save().ConfigureAwait(false);
    }

    public async Task LoggedIn(ulong clientSteamId, string refreshToken, string? accessToken = null, string? guardData = null)
    {
        Account.RunConfig.SteamId = clientSteamId;
        Account.RunConfig.Token = refreshToken;
        if (!string.IsNullOrEmpty(accessToken))
        {
            Account.RunConfig.AccessToken = accessToken;
        }

        if (!string.IsNullOrEmpty(guardData))
        {
            Account.RunConfig.GuardData = guardData;
        }

        await Save().ConfigureAwait(false);
    }

    public async Task UpdateTokens(string? accessToken, string? refreshToken = null)
    {
        if (!string.IsNullOrEmpty(accessToken))
        {
            Account.RunConfig.AccessToken = accessToken;
        }

        if (!string.IsNullOrEmpty(refreshToken))
        {
            Account.RunConfig.Token = refreshToken;
        }

        await Save().ConfigureAwait(false);
    }

    public async Task ResetLicensesToAdd()
    {
        Account.RunConfig.AppsToAdd.Clear();
        Account.RunConfig.PackagesToAdd.Clear();
        await Save().ConfigureAwait(false);
    }

    public async Task Plays()
    {
        await SafeExecute(() => callbacks.OnPlaysAsync(Account)).ConfigureAwait(false);
    }

    public async Task ItemDropped(string resultItemJson)
    {
        await SafeExecute(() => callbacks.OnItemDroppedAsync(Account, resultItemJson)).ConfigureAwait(false);
    }

    public async Task GetOwnedGames()
    {
        await SafeExecute(() => callbacks.OnGetOwnedGamesAsync(Account)).ConfigureAwait(false);
    }

    public async Task UpdateOwnedApps(List<uint> owned, List<uint> notOwned)
    {
        Account.RunConfig.OwnedApps = owned;
        Account.RunConfig.NotOwnedApps = notOwned;
        await SafeExecute(() => callbacks.OnUpdateOwnedAppsAsync(Account, owned, notOwned)).ConfigureAwait(false);
    }

    public async Task Disconnected(string? reason = null)
    {
        await SafeExecute(() => callbacks.OnDisconnectedAsync(workerId, Account, reason)).ConfigureAwait(false);
    }

    public async Task Completed()
    {
        await SafeExecute(() => callbacks.OnCompletedAsync(workerId, Account)).ConfigureAwait(false);
    }

    public async Task ReportStatus(BotStatus status)
    {
        await SafeExecute(() => callbacks.OnStatusChangedAsync(Account, status)).ConfigureAwait(false);
    }

    private async Task Save()
    {
        await SafeExecute(() => callbacks.OnSaveAsync(Account)).ConfigureAwait(false);
    }

    private async Task SafeExecute(Func<Task> func)
    {
        try
        {
            await func().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.Error(e, "Error while notifying host");
        }
    }
}
