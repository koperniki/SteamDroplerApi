using Microsoft.AspNetCore.SignalR;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi;

public interface IUiHubClient
{
    Task AccountUpdated(AccountDashboardDto account);
    Task DropAdded(string accountName, DropRecordDto drop, int accountDropCount, int totalDropCount);
    Task ItemMappingsUpdated(List<SteamItemDescription> items);
    Task WorkerLog(string accountName, string line);
}

public class UiHub : Hub<IUiHubClient>
{
    public static string GetLogGroupName(string accountName) =>
        $"logs:{accountName.Trim().ToLowerInvariant()}";

    public Task SubscribeAccountLogs(string accountName)
    {
        return Groups.AddToGroupAsync(Context.ConnectionId, GetLogGroupName(accountName));
    }

    public Task UnsubscribeAccountLogs(string accountName)
    {
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, GetLogGroupName(accountName));
    }
}
