using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Worker.Logic.SteamKitExtensions;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamDroplerApi.Worker.Logic;

public class DropHandler
{
    private readonly AccountTracker _accountTracker;
    private readonly SteamClient _client;
    private readonly MainConfig _mainConfig;
    private readonly HashSet<uint> _skipGames;
    private readonly SemaphoreSlim _sendGate;
    private readonly ILogger _logger;
    private readonly InventoryWithErrorTracking _inventoryService;
    private readonly Dictionary<uint, DateTime> _times;

    public DropHandler(AccountTracker accountTracker, SteamClient client, MainConfig mainConfig,
        HashSet<uint> skipGames, SemaphoreSlim sendGate, ILogger logger)
    {
        _accountTracker = accountTracker;
        _client = client;
        _mainConfig = mainConfig;
        _skipGames = skipGames;
        _sendGate = sendGate;
        _logger = logger;
        var steamUnifiedMessages = client.GetRequiredHandler<SteamUnifiedMessages>();
        _inventoryService = steamUnifiedMessages.CreateService<InventoryWithErrorTracking>();
        _times = new Dictionary<uint, DateTime>();
    }

    public async Task DetectingDroppableGames(CancellationToken token)
    {
        if (_accountTracker.Account.RunConfig.ForceCheckOwnedApps == false)
        {
            var cachedNotOwned = _accountTracker.Account.RunConfig.NotOwnedApps ?? [];
            _skipGames.UnionWith(cachedNotOwned);

            var configuredGames = _mainConfig.DropConfig.Select(t => t.GameId).Distinct().ToList();
            if (configuredGames.Count > 0 && configuredGames.All(id => _skipGames.Contains(id)))
            {
                _logger.Warning(
                    "All {count} configured game(s) are cached in NotOwnedApps for '{account}' (ForceCheckOwnedApps=false); no drops will be requested until Run JSON is cleared or ForceCheckOwnedApps is set to true.",
                    configuredGames.Count, _accountTracker.Account.Name);
                Log.Logger.Warning(
                    "Account {account}: all {count} configured game(s) are in Run/NotOwnedApps cache — bot will not request drops (clear Run/{account}.json to re-check).",
                    _accountTracker.Account.Name, configuredGames.Count);
            }

            return;
        }

        await _accountTracker.GetOwnedGames();

        var existingOwned = _accountTracker.Account.RunConfig.OwnedApps ?? [];
        var gamesToCheck = _mainConfig
            .DropConfig
            .GroupBy(t => t.GameId)
            .Select(t => new
            {
                GameId = t.Key,
                ItemDefId = t.SelectMany(x => x.DropItemIds).FirstOrDefault(),
            })
            .Where(x => x.ItemDefId > 0 && !existingOwned.Contains(x.GameId))
            .ToList();

        foreach (var pair in gamesToCheck)
        {
            if (token.IsCancellationRequested || !_client.IsConnected)
            {
                return;
            }
            try
            {
                await TryDropItem(token, pair.GameId, pair.ItemDefId);
                await Task.Delay(100, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                //
            }
        }

        var gamesInConfig = _mainConfig.DropConfig.Select(t => t.GameId).Distinct().ToList();
        var notOwned = _skipGames.ToList();
        var owned = gamesInConfig.Except(notOwned).Union(existingOwned).ToList();

        await _accountTracker.UpdateOwnedApps(owned, notOwned);
    }


    public async Task DropOnceAsync(CancellationToken token)
    {
        await _accountTracker.ReportStatus(BotStatus.TryDrop);
        var distinctConfigs = GetDistinctDropConfigs(_mainConfig).Values;

        foreach (var dropConfig in distinctConfigs)
        {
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
                    if (_mainConfig.IdDropCooldown > 0)
                    {
                        await Task.Delay(_mainConfig.IdDropCooldown * 1000, token);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Error while DropOnceAsync");
                }
            }
        }
    }

    public async Task DropTask(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var dropConfig = GetNextGameConfigsToDrop(_mainConfig);

            if (dropConfig == null)
            {
                await Task.Delay(1000, token);
                continue;
            }

            await _accountTracker.ReportStatus(BotStatus.TryDrop);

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
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Error while DropTask");
                }
            }

            _times[dropConfig.GameId] = DateTime.UtcNow + TimeSpan.FromMinutes(dropConfig.CheckItemDropCooldown!.Value);
            await _accountTracker.ReportStatus(BotStatus.Idle);
        }
    }


    private static Dictionary<uint, DropConfig> GetDistinctDropConfigs(MainConfig mainConfig)
    {
        return mainConfig
            .DropConfig
            .GroupBy(t => t.GameId)
            .Select(t => new DropConfig()
            {
                GameId = t.Key,
                DropItemIds = t.SelectMany(x => x.DropItemIds).ToList(),
                CheckItemDropCooldown = t.Min(x => x.CheckItemDropCooldown) ?? mainConfig.CheckItemDropCooldown
            }).ToDictionary(t => t.GameId);
    }

    private DropConfig? GetNextGameConfigsToDrop(MainConfig mainConfig)
    {
        var distinctConfig = GetDistinctDropConfigs(mainConfig);


        foreach (var config in distinctConfig)
        {
            if (!_times.ContainsKey(config.Key))
            {
                _times[config.Key] = DateTime.MinValue;
            }
        }

        var now = DateTime.UtcNow;
        var possibleToCheckDrop = _times
            .Where(t => t.Value <= now && distinctConfig.ContainsKey(t.Key))
            .OrderBy(t => t.Value)
            .FirstOrDefault();

        if (possibleToCheckDrop.Key != 0 && distinctConfig.TryGetValue(possibleToCheckDrop.Key, out var selected))
        {
            return selected;
        }

        return null;
    }

    private async Task TryDropItem(CancellationToken token, uint gameId, uint itemId)
    {
        var executed = false;
        do
        {
            if (token.IsCancellationRequested || !_client.IsConnected)
            {
                return;
            }

            var reqkf = new CInventory_ConsumePlaytime_Request
            {
                appid = gameId,
                itemdefid = itemId
            };
            _logger.Information("Requesting drop (ConsumePlaytime): gameId={gameId}, itemDefId={itemId}",
                gameId, itemId);
            try
            {
                AsyncJob<SteamUnifiedMessages.ServiceMethodResponse<CInventory_Response>> job;
                await _sendGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!_client.IsConnected)
                    {
                        return;
                    }

                    job = _inventoryService.ConsumePlaytime(reqkf);
                }
                finally
                {
                    _sendGate.Release();
                }

                var response = await job;
                var errorMessage = _inventoryService.TakeErrorMessage(response.JobID);

                var result = response.Body;
                if (response.Result == EResult.Fail && !string.IsNullOrEmpty(errorMessage) &&
                    errorMessage == "User must be allowed to play game to access inventory.")
                {
                    _logger.Information("Game {gameId} is not owned on this account ({result}) — adding to skip list",
                        gameId, errorMessage);
                    _skipGames.Add(gameId);
                }

                if (!string.IsNullOrEmpty(result.item_json) && result.item_json != "[]")
                {
                    _logger.Information("ItemDropped: {result}", result.item_json);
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

                _logger.Error(e, "Error while requesting drop for gameId={gameId}, itemDefId={itemId}", gameId, itemId);
                _logger.Information("Retrying drop request for gameId={gameId}, itemDefId={itemId} in {cooldown}s",
                    gameId, itemId, _mainConfig.IdDropErrorCooldown);
                await Task.Delay(_mainConfig.IdDropErrorCooldown * 1000, token);
            }
        } while (!executed);
    }
}