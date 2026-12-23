using Microsoft.AspNetCore.SignalR.Client;
using Serilog;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Worker;

public class AccountTracker(Account account, HubConnection connection)
{
    public Account Account { get; } = account;

    public async Task LoginWithError(string eMessage)
    {
        await SafeExecute(async () => await connection.InvokeAsync("LoginWithError", eMessage));
    }

    public async Task ExitWithError(string eMessage)
    {
        await SafeExecute(async () => await connection.InvokeAsync("ExitWithError", eMessage));
    }

    public async Task TokenExpired()
    {
        Account.RunConfig.Token = null;
        Account.RunConfig.AccessToken = null;
        await Save();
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

        await Save();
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

        await Save();
    }

    public async Task ResetLicensesToAdd()
    {
        Account.RunConfig.AppsToAdd.Clear();
        Account.RunConfig.PackagesToAdd.Clear();
        await Save();
    }

    public async Task Plays()
    {
        await SafeExecute(async () => await connection.InvokeAsync("Plays"));
    }

    public async Task ItemDropped(string resultItemJson)
    {
        await SafeExecute(async () => await connection.InvokeAsync("ItemDropped", resultItemJson));
    }

    public async Task GetOwnedGames()
    {
        await SafeExecute(async () => await connection.InvokeAsync("GetOwnedGames"));
    }

    public async Task UpdateOwnedApps(List<uint> owned, List<uint> notOwned)
    {
        Account.RunConfig.OwnedApps = owned;
        Account.RunConfig.NotOwnedApps = notOwned;
        await SafeExecute(async () => await connection.InvokeAsync("UpdateOwnedApps", owned, notOwned));
    }

    public async Task Disconnected(string? reason = null)
    {
        await SafeExecute(async () => await connection.InvokeAsync("Disconnected", reason));
    }

    public async Task Completed()
    {
        await SafeExecute(async () => await connection.InvokeAsync("Completed"));
    }

    public async Task ReportStatus(BotStatus status)
    {
        await SafeExecute(async () => await connection.SendAsync("UpdateStatus", status));
    }

    private async Task Save()
    {
        await SafeExecute(async () => await connection.InvokeAsync("Save", Account));
    }

    private async Task SafeExecute(Func<Task> func)
    {
        try
        {
            await func();
        }
        catch (Exception e)
        {
            Log.Logger.Error(e, "Error while notify host");
        }
    }
}
