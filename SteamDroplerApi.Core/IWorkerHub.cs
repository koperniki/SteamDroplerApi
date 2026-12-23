using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core;

public interface IWorkerHub
{
    Task Start(int serverRecordMod, Account account, MainConfig mainConfig);
    Task AddApps(List<uint> appIds);
    Task AddPackage(uint packageId);
    Task UpdateDropConfig(List<DropConfig> dropConfig);
    Task Stop();
}