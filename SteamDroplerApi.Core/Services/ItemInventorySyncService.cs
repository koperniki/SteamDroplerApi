using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public sealed class ItemInventorySyncService : IDisposable
{
    private const int DefaultContextId = 2;
    private const int MaxResolveAttempts = 3;
    private static readonly TimeSpan DropSettleDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RequestPacingDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan RateLimitBackoff = TimeSpan.FromMinutes(10);

    private sealed class PendingLookup
    {
        public required string AccountName { get; init; }
        public required uint AppId { get; init; }
        public required string ItemDefId { get; init; }
        public required string ItemId { get; set; }
        public required DateTime EnqueuedAtUtc { get; set; }
        public int Attempts { get; set; }
    }

    private sealed class ParsedInventoryData
    {
        public Dictionary<string, (string ClassId, string InstanceId)> AssetToClass { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string ClassId, string InstanceId), JObject> Descriptions { get; } = new();
    }

    private readonly ILogger<ItemInventorySyncService> _logger;
    private readonly MainConfigService _mainConfigService;
    private readonly AccountConfigService _accountConfigService;
    private readonly ItemDescriptionService _itemDescriptionService;
    private readonly HttpClient _httpClient;

    private readonly object _queueLock = new();
    private readonly Dictionary<(string AccountName, uint AppId), Dictionary<string, PendingLookup>> _pending = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastAccountSyncUtc = new(StringComparer.OrdinalIgnoreCase);

    private readonly CancellationTokenSource _cts = new();
    private Task? _workerTask;
    private DateTime _globalRateLimitUntilUtc = DateTime.MinValue;

    public event Func<IReadOnlyList<SteamItemDescription>, Task>? MappingsUpdated;

    public ItemInventorySyncService(
        ILogger<ItemInventorySyncService> logger,
        MainConfigService mainConfigService,
        AccountConfigService accountConfigService,
        ItemDescriptionService itemDescriptionService)
    {
        _logger = logger;
        _mainConfigService = mainConfigService;
        _accountConfigService = accountConfigService;
        _itemDescriptionService = itemDescriptionService;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SteamDroplerApi/1.0");
    }

    public Task StartAsync()
    {
        if (_mainConfigService.MainConfig?.EnableInventorySync != true)
        {
            return Task.CompletedTask;
        }

        _workerTask = Task.Run(() => RunLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_workerTask != null)
        {
            try
            {
                await _workerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void EnqueueAfterDrop(Account account, IEnumerable<DropResult> items)
    {
        if (_mainConfigService.MainConfig?.EnableInventorySync != true)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var addedCount = 0;

        lock (_queueLock)
        {
            foreach (var item in items)
            {
                if (item.AppId <= 0 ||
                    string.IsNullOrWhiteSpace(item.ItemDefId) ||
                    string.IsNullOrWhiteSpace(item.ItemId))
                {
                    continue;
                }

                var appId = (uint)item.AppId;
                var itemDefId = item.ItemDefId.Trim();
                var itemId = item.ItemId.Trim();

                if (_itemDescriptionService.Contains(appId, itemDefId))
                {
                    continue;
                }

                var batchKey = (account.Name.ToLowerInvariant(), appId);
                if (!_pending.TryGetValue(batchKey, out var defMap))
                {
                    defMap = new Dictionary<string, PendingLookup>(StringComparer.OrdinalIgnoreCase);
                    _pending[batchKey] = defMap;
                }

                defMap[itemDefId] = new PendingLookup
                {
                    AccountName = account.Name,
                    AppId = appId,
                    ItemDefId = itemDefId,
                    ItemId = itemId,
                    EnqueuedAtUtc = now,
                    Attempts = 0
                };
                addedCount++;
            }
        }

        if (addedCount > 0)
        {
            _logger.LogInformation(
                "Account {account}: queued {count} unknown itemDef(s) for Steam Web API inventory lookup (account cooldown: {cooldown} min).",
                account.Name, addedCount, GetCooldownMinutes());
        }
    }

    private int GetCooldownMinutes()
    {
        var configured = _mainConfigService.MainConfig?.InventorySyncCooldownMinutes ?? 5;
        return Math.Max(1, configured);
    }

    private string GetItemLanguage()
    {
        var lang = _mainConfigService.MainConfig?.ItemLanguage;
        return string.IsNullOrWhiteSpace(lang) ? "english" : lang.Trim().ToLowerInvariant();
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;
                if (now < _globalRateLimitUntilUtc)
                {
                    await Task.Delay(1_000, token).ConfigureAwait(false);
                    continue;
                }

                var batch = TryPickNextReadyBatch(now);
                if (batch == null)
                {
                    await Task.Delay(1_000, token).ConfigureAwait(false);
                    continue;
                }

                var (accountName, appId, items) = batch.Value;
                await ProcessBatchAsync(accountName, appId, items, token).ConfigureAwait(false);

                await Task.Delay(RequestPacingDelay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error in ItemInventorySyncService loop");
        }
    }

    private (string AccountName, uint AppId, List<PendingLookup> Items)? TryPickNextReadyBatch(DateTime nowUtc)
    {
        var cooldown = TimeSpan.FromMinutes(GetCooldownMinutes());

        lock (_queueLock)
        {
            // First prune items that were already resolved into the shared cache by another bot.
            var emptyKeys = new List<(string, uint)>();
            foreach (var (key, defMap) in _pending)
            {
                var resolvedKeys = defMap.Keys
                    .Where(defId => _itemDescriptionService.Contains(key.AppId, defId))
                    .ToList();
                foreach (var resolved in resolvedKeys)
                {
                    defMap.Remove(resolved);
                }

                if (defMap.Count == 0)
                {
                    emptyKeys.Add(key);
                }
            }

            foreach (var key in emptyKeys)
            {
                _pending.Remove(key);
            }

            (string AccountName, uint AppId, List<PendingLookup> Items)? selected = null;
            DateTime oldestEnqueued = DateTime.MaxValue;

            foreach (var (key, defMap) in _pending)
            {
                var sample = defMap.Values.First();
                if (_lastAccountSyncUtc.TryGetValue(sample.AccountName, out var lastSync) &&
                    nowUtc - lastSync < cooldown)
                {
                    continue;
                }

                var readyItems = defMap.Values
                    .Where(p => nowUtc - p.EnqueuedAtUtc >= DropSettleDelay)
                    .ToList();

                if (readyItems.Count == 0)
                {
                    continue;
                }

                var earliest = readyItems.Min(p => p.EnqueuedAtUtc);
                if (earliest < oldestEnqueued)
                {
                    oldestEnqueued = earliest;
                    selected = (sample.AccountName, key.AppId, readyItems);
                }
            }

            return selected;
        }
    }

    private async Task ProcessBatchAsync(
        string accountName,
        uint appId,
        List<PendingLookup> items,
        CancellationToken token)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account?.RunConfig.SteamId is not > 0)
        {
            _logger.LogDebug("Account {account}: SteamId is unavailable, skipping inventory lookup for app {appId}.",
                accountName, appId);
            MarkFailedAttempts(accountName, appId, items);
            return;
        }

        // Enforce per-account 5-minute cooldown from the moment we start querying Steam.
        _lastAccountSyncUtc[accountName] = DateTime.UtcNow;

        var steamId = account.RunConfig.SteamId.Value;
        var accessToken = account.RunConfig.AccessToken;
        var webApiKey = _mainConfigService.MainConfig?.SteamWebApiKey;
        var language = GetItemLanguage();
        var targetAssetIds = items.Select(i => i.ItemId).Distinct(StringComparer.Ordinal).ToList();

        ParsedInventoryData? inventoryData = null;

        // 1) Primary: Steam Web API IEconService/GetInventoryItemsWithDescriptions/v1 using account access_token (or optional API key)
        if (!string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(webApiKey))
        {
            inventoryData = await FetchViaEconWebApiAsync(
                steamId, appId, accessToken, webApiKey, language, targetAssetIds, useAssetFilter: true, token).ConfigureAwait(false);

            var matchedAny = inventoryData != null && targetAssetIds.Any(id => inventoryData.AssetToClass.ContainsKey(id));
            if (!matchedAny && !token.IsCancellationRequested && DateTime.UtcNow >= _globalRateLimitUntilUtc)
            {
                // Fallback without assetids filter (covers games that stack/re-index freshly dropped assets)
                inventoryData = await FetchViaEconWebApiAsync(
                    steamId, appId, accessToken, webApiKey, language, targetAssetIds, useAssetFilter: false, token).ConfigureAwait(false);
            }
        }

        // 2) Fallback: Steam Community inventory endpoint (works for public inventories or with steamLoginSecure cookie)
        if ((inventoryData == null || !targetAssetIds.Any(id => inventoryData.AssetToClass.ContainsKey(id))) &&
            !token.IsCancellationRequested &&
            DateTime.UtcNow >= _globalRateLimitUntilUtc)
        {
            var communityData = await FetchViaCommunityInventoryAsync(
                steamId, appId, accessToken, language, token).ConfigureAwait(false);
            if (communityData != null)
            {
                inventoryData = communityData;
            }
        }

        if (inventoryData == null)
        {
            MarkFailedAttempts(accountName, appId, items);
            return;
        }

        var newlyResolved = new List<SteamItemDescription>();
        var unresolved = new List<PendingLookup>();

        foreach (var pending in items)
        {
            if (inventoryData.AssetToClass.TryGetValue(pending.ItemId, out var classPair) &&
                (inventoryData.Descriptions.TryGetValue(classPair, out var descObj) ||
                 inventoryData.Descriptions.TryGetValue((classPair.ClassId, "0"), out descObj)))
            {
                var mapped = BuildItemDescription(appId, pending.ItemDefId, descObj);
                if (mapped != null)
                {
                    newlyResolved.Add(mapped);
                    continue;
                }
            }

            unresolved.Add(pending);
        }

        if (newlyResolved.Count > 0)
        {
            var saved = await _itemDescriptionService.UpsertRangeAsync(newlyResolved).ConfigureAwait(false);
            RemoveResolvedFromQueue(newlyResolved);

            foreach (var item in saved)
            {
                _logger.LogInformation(
                    "Resolved item mapping: appId={appId}, itemDef={itemDef} -> \"{name}\" (rarity: {rarity}, tier: {tier}, color: {color})",
                    item.AppId, item.ItemDefId, item.Name, item.Rarity ?? "-", item.RarityTier, item.Color ?? "-");
            }

            if (saved.Count > 0 && MappingsUpdated != null)
            {
                try
                {
                    await MappingsUpdated.Invoke(saved).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error while broadcasting updated item mappings");
                }
            }
        }

        if (unresolved.Count > 0)
        {
            MarkFailedAttempts(accountName, appId, unresolved);
        }
    }

    private async Task<ParsedInventoryData?> FetchViaEconWebApiAsync(
        ulong steamId,
        uint appId,
        string? accessToken,
        string? webApiKey,
        string language,
        List<string> assetIds,
        bool useAssetFilter,
        CancellationToken token)
    {
        try
        {
            var inputObj = new JObject
            {
                ["steamid"] = steamId.ToString(),
                ["appid"] = appId,
                ["contextid"] = DefaultContextId.ToString(),
                ["get_descriptions"] = true,
                ["language"] = language,
                ["count"] = useAssetFilter ? Math.Max(50, assetIds.Count) : 200
            };

            if (useAssetFilter && assetIds.Count > 0)
            {
                inputObj["filters"] = new JObject
                {
                    ["assetids"] = new JArray(assetIds)
                };
            }

            var authParam = !string.IsNullOrWhiteSpace(accessToken)
                ? $"access_token={Uri.EscapeDataString(accessToken)}"
                : $"key={Uri.EscapeDataString(webApiKey!)}";

            var url = $"https://api.steampowered.com/IEconService/GetInventoryItemsWithDescriptions/v1/?{authParam}&input_json={Uri.EscapeDataString(inputObj.ToString(Formatting.None))}";

            using var response = await _httpClient.GetAsync(url, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                ApplyRateLimitBackoff(response, "IEconService");
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("IEconService returned HTTP {status} for steamId={steamId}, appId={appId}.",
                    (int)response.StatusCode, steamId, appId);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var root = JObject.Parse(body);
            var respNode = root["response"] as JObject;
            if (respNode == null)
            {
                return null;
            }

            return ParseInventoryPayload(respNode);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "IEconService inventory fetch failed for steamId={steamId}, appId={appId}.", steamId, appId);
            return null;
        }
    }

    private async Task<ParsedInventoryData?> FetchViaCommunityInventoryAsync(
        ulong steamId,
        uint appId,
        string? accessToken,
        string language,
        CancellationToken token)
    {
        try
        {
            var url = $"https://steamcommunity.com/inventory/{steamId}/{appId}/{DefaultContextId}?l={Uri.EscapeDataString(language)}&count=100";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                var steamLoginSecure = Uri.EscapeDataString($"{steamId}||{accessToken}");
                request.Headers.Add("Cookie", $"steamLoginSecure={steamLoginSecure}");
            }

            using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                ApplyRateLimitBackoff(response, "SteamCommunity");
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("SteamCommunity inventory returned HTTP {status} for steamId={steamId}, appId={appId}.",
                    (int)response.StatusCode, steamId, appId);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var root = JObject.Parse(body);
            return ParseInventoryPayload(root);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SteamCommunity inventory fetch failed for steamId={steamId}, appId={appId}.", steamId, appId);
            return null;
        }
    }

    private void ApplyRateLimitBackoff(HttpResponseMessage response, string source)
    {
        var retryAfter = response.Headers.RetryAfter?.Delta;
        var wait = retryAfter.HasValue && retryAfter.Value > RateLimitBackoff
            ? retryAfter.Value
            : RateLimitBackoff;
        _globalRateLimitUntilUtc = DateTime.UtcNow + wait;
        _logger.LogWarning("Steam {source} returned HTTP 429; pausing inventory item lookups for {minutes:F1} min.",
            source, wait.TotalMinutes);
    }

    private static ParsedInventoryData ParseInventoryPayload(JObject container)
    {
        var parsed = new ParsedInventoryData();

        if (container["descriptions"] is JArray descriptions)
        {
            foreach (var token in descriptions.OfType<JObject>())
            {
                var classId = token["classid"]?.ToString();
                var instanceId = token["instanceid"]?.ToString() ?? "0";
                if (!string.IsNullOrEmpty(classId))
                {
                    parsed.Descriptions[(classId, instanceId)] = token;
                }
            }
        }

        if (container["assets"] is JArray assets)
        {
            foreach (var token in assets.OfType<JObject>())
            {
                var assetId = token["assetid"]?.ToString();
                var classId = token["classid"]?.ToString();
                var instanceId = token["instanceid"]?.ToString() ?? "0";
                if (!string.IsNullOrEmpty(assetId) && !string.IsNullOrEmpty(classId))
                {
                    parsed.AssetToClass[assetId] = (classId, instanceId);
                }
            }
        }

        return parsed;
    }

    private static SteamItemDescription? BuildItemDescription(uint appId, string itemDefId, JObject desc)
    {
        var name = desc["name"]?.ToString();
        var marketName = desc["market_name"]?.ToString();
        var marketHashName = desc["market_hash_name"]?.ToString();
        var displayName = !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : (!string.IsNullOrWhiteSpace(marketName) ? marketName.Trim() : marketHashName?.Trim());

        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        var itemType = desc["type"]?.ToString()?.Trim();
        var nameColor = desc["name_color"]?.ToString();
        var bgColor = RarityClassifier.NormalizeHexColor(desc["background_color"]?.ToString());
        var iconUrl = RarityClassifier.BuildIconUrl(desc["icon_url"]?.ToString() ?? desc["icon_url_large"]?.ToString());

        var tags = new List<SteamEconTagInfo>();
        if (desc["tags"] is JArray tagsArray)
        {
            foreach (var tagObj in tagsArray.OfType<JObject>())
            {
                tags.Add(new SteamEconTagInfo(
                    Category: tagObj["category"]?.ToString(),
                    InternalName: tagObj["internal_name"]?.ToString(),
                    LocalizedCategoryName: tagObj["localized_category_name"]?.ToString(),
                    LocalizedTagName: tagObj["localized_tag_name"]?.ToString(),
                    Color: tagObj["color"]?.ToString()));
            }
        }

        var (rarityLabel, rarityTier, rarityColor) = RarityClassifier.Classify(nameColor, itemType, tags);

        return new SteamItemDescription
        {
            AppId = appId,
            ItemDefId = itemDefId,
            Name = displayName,
            MarketHashName = string.IsNullOrWhiteSpace(marketHashName) ? null : marketHashName.Trim(),
            Type = string.IsNullOrWhiteSpace(itemType) ? null : itemType,
            Rarity = rarityLabel,
            RarityTier = rarityTier,
            Color = rarityColor,
            BackgroundColor = bgColor,
            IconUrl = iconUrl,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    private void RemoveResolvedFromQueue(List<SteamItemDescription> resolvedItems)
    {
        var resolvedSet = resolvedItems
            .Select(i => (i.AppId, i.ItemDefId.ToLowerInvariant()))
            .ToHashSet();

        lock (_queueLock)
        {
            var emptyBatches = new List<(string, uint)>();
            foreach (var (key, defMap) in _pending)
            {
                var toRemove = defMap.Keys
                    .Where(defId => resolvedSet.Contains((key.AppId, defId.ToLowerInvariant())))
                    .ToList();
                foreach (var defId in toRemove)
                {
                    defMap.Remove(defId);
                }

                if (defMap.Count == 0)
                {
                    emptyBatches.Add(key);
                }
            }

            foreach (var key in emptyBatches)
            {
                _pending.Remove(key);
            }
        }
    }

    private void MarkFailedAttempts(string accountName, uint appId, List<PendingLookup> items)
    {
        var batchKey = (accountName.ToLowerInvariant(), appId);
        lock (_queueLock)
        {
            if (!_pending.TryGetValue(batchKey, out var defMap))
            {
                return;
            }

            foreach (var item in items)
            {
                if (!defMap.TryGetValue(item.ItemDefId, out var current))
                {
                    continue;
                }

                current.Attempts++;
                if (current.Attempts >= MaxResolveAttempts)
                {
                    defMap.Remove(item.ItemDefId);
                    _logger.LogDebug(
                        "Account {account}: giving up on inventory lookup for appId={appId}, itemDef={itemDef} after {attempts} attempts.",
                        accountName, appId, item.ItemDefId, current.Attempts);
                }
            }

            if (defMap.Count == 0)
            {
                _pending.Remove(batchKey);
            }
        }
    }

    public void Dispose()
    {
        _cts.Dispose();
        _httpClient.Dispose();
    }
}
