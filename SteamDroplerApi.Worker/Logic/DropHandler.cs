using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Worker.Logic.SteamKitExtensions;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamDroplerApi.Worker.Logic;

public class DropHandler
{
    private readonly AccountTracker _accountTracker;
    private readonly MainConfig _mainConfig;
    private readonly HashSet<uint> _skipGames;
    private readonly InventoryWithErrorTracking _inventoryService;
    private readonly Dictionary<uint, DateTime> _times;

    public DropHandler(AccountTracker accountTracker, SteamClient client, MainConfig mainConfig,
        HashSet<uint> skipGames)
    {
        _accountTracker = accountTracker;
        _mainConfig = mainConfig;
        _skipGames = skipGames;
        var steamUnifiedMessages = client.GetRequiredHandler<SteamUnifiedMessages>();
        _inventoryService = steamUnifiedMessages.CreateService<InventoryWithErrorTracking>();
        _times = new Dictionary<uint, DateTime>();
    }

    public async Task DetectingDroppableGames(CancellationToken token)
    {
        if (_accountTracker.Account.RunConfig.ForceCheckOwnedApps == false)
        {
            _skipGames.UnionWith(_accountTracker.Account.RunConfig.NotOwnedApps);
            return;
        }

        await _accountTracker.GetOwnedGames();

        var gamesToCheck = _mainConfig
            .DropConfig
            .GroupBy(t => t.GameId)
            .Select(t => new
            {
                GameId = t.Key,
                ItemDefId = t.SelectMany(x => x.DropItemIds).First(),
            }).Where(x => !_accountTracker.Account.RunConfig.OwnedApps.Contains(x.GameId)).ToList();

        foreach (var pair in gamesToCheck)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await TryDropItem(token, pair.GameId, pair.ItemDefId);
                await Task.Delay(100);
            }
            catch
            {
                //
            }
        }

        var gamesInConfig = _mainConfig.DropConfig.Select(t => t.GameId).Distinct().ToList();
        var notOwned = _skipGames.ToList();
        var owned = gamesInConfig.Except(notOwned).Union(_accountTracker.Account.RunConfig.OwnedApps).ToList();

        await _accountTracker.UpdateOwnedApps(owned, notOwned);
    }


    public async Task DropTask(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var dropConfig = GetNextGameConfigsToDrop(_mainConfig);

            if (dropConfig == null)
            {
                await Task.Delay(1000);
                continue;
            }

            foreach (var itemId in dropConfig.DropItemIds)
            {
                if (_skipGames.Contains(dropConfig.GameId))
                {
                    break;
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    await TryDropItem(token, dropConfig.GameId, itemId);
                    await Task.Delay(_mainConfig.IdDropCooldown * 1000, token);
                }
                catch (Exception e)
                {
                    Log.Error(e, "Error while DropTask");
                }
            }

            _times[dropConfig.GameId] = DateTime.UtcNow + TimeSpan.FromMinutes(dropConfig.CheckItemDropCooldown!.Value);
        }
    }


    private DropConfig? GetNextGameConfigsToDrop(MainConfig mainConfig)
    {
        var distinctConfig = mainConfig
            .DropConfig
            .GroupBy(t => t.GameId)
            .Select(t => new DropConfig()
            {
                GameId = t.Key,
                DropItemIds = t.SelectMany(x => x.DropItemIds).ToList(),
                CheckItemDropCooldown = t.Min(x => x.CheckItemDropCooldown) ?? mainConfig.CheckItemDropCooldown
            }).ToDictionary(t => t.GameId);


        foreach (var config in distinctConfig)
        {
            if (!_times.ContainsKey(config.Key))
            {
                _times[config.Key] = DateTime.MinValue;
            }
        }

        var now = DateTime.UtcNow;
        var possibleToCheckDrop = _times.Where(t => t.Value <= now).OrderBy(t => t.Value).FirstOrDefault();

        if (possibleToCheckDrop.Key != 0)
        {
            return distinctConfig[possibleToCheckDrop.Key];
        }

        return null;
    }

    private async Task TryDropItem(CancellationToken token, uint gameId, uint itemId)
    {
        var executed = false;
        do
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var reqkf = new CInventory_ConsumePlaytime_Request
            {
                appid = gameId,
                itemdefid = itemId
            };
            Log.Logger.Information("Sent CInventory_ConsumePlaytime_Request: gameId: {gameId} itemId: {itemId}",
                gameId, itemId);
            try
            {
                var response = await _inventoryService.ConsumePlaytime(reqkf);
                var errorMessage = _inventoryService.TakeErrorMessage(response.JobID);

                var result = response.Body;
                if (response.Result == EResult.Fail && !string.IsNullOrEmpty(errorMessage) &&
                    errorMessage == "User must be allowed to play game to access inventory.")
                {
                    Log.Logger.Information("response result {resp} {result}", response.Result, errorMessage);
                    _skipGames.Add(gameId);
                }

                if (!string.IsNullOrEmpty(result.item_json) && result.item_json != "[]")
                {
                    Log.Logger.Information("ItemDropped: {result}", result.item_json);
                    await _accountTracker.ItemDropped(result.item_json);
                }

                executed = true;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Log.Logger.Error(e, "Error while sending CInventory_ConsumePlaytime_Request");
                Log.Logger.Information($"try again after wait {_mainConfig.IdDropErrorCooldown} sec");
                await Task.Delay(_mainConfig.IdDropErrorCooldown * 1000, token);
            }
        } while (!executed);
    }
}