using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public sealed partial class ItemDescriptionService
{
    private static readonly string CacheFilePath =
        Path.Combine(ConfigsPathResolver.GetConfigsRoot(), "ItemDescriptions.json");

    private readonly ILogger<ItemDescriptionService> _logger;
    private readonly object _cacheLock = new();
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private ItemDescriptionsCache _cache = new();

    [GeneratedRegex(@"^(?<appId>\d+)\b")]
    private static partial Regex LeadingAppIdRegex();

    public ItemDescriptionService(ILogger<ItemDescriptionService> logger)
    {
        _logger = logger;
    }

    public async Task StartAsync()
    {
        if (!File.Exists(CacheFilePath))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(CacheFilePath, Encoding.UTF8).ConfigureAwait(false);
            var loaded = JsonConvert.DeserializeObject<ItemDescriptionsCache>(json);
            if (loaded?.Apps != null)
            {
                lock (_cacheLock)
                {
                    _cache = loaded;
                }

                var totalItems = loaded.Apps.Values.Sum(d => d.Count);
                _logger.LogInformation("ItemDescriptions.json loaded ({apps} app(s), {items} item mapping(s)).",
                    loaded.Apps.Count, totalItems);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load ItemDescriptions.json; starting with an empty item cache.");
            lock (_cacheLock)
            {
                _cache = new ItemDescriptionsCache();
            }
        }
    }

    public bool TryGet(uint appId, string? itemDefId, out SteamItemDescription? description)
    {
        description = null;
        if (appId == 0 || string.IsNullOrWhiteSpace(itemDefId))
        {
            return false;
        }

        var key = itemDefId.Trim();
        lock (_cacheLock)
        {
            if (_cache.Apps.TryGetValue(appId, out var appItems) &&
                appItems.TryGetValue(key, out var found))
            {
                description = found;
                return true;
            }
        }

        return false;
    }

    public bool Contains(uint appId, string? itemDefId) => TryGet(appId, itemDefId, out _);

    public async Task<List<SteamItemDescription>> UpsertRangeAsync(IEnumerable<SteamItemDescription> items)
    {
        var updated = new List<SteamItemDescription>();
        string? serializedSnapshot = null;

        lock (_cacheLock)
        {
            foreach (var item in items)
            {
                if (item.AppId == 0 || string.IsNullOrWhiteSpace(item.ItemDefId) || string.IsNullOrWhiteSpace(item.Name))
                {
                    continue;
                }

                var key = item.ItemDefId.Trim();
                if (!_cache.Apps.TryGetValue(item.AppId, out var appItems))
                {
                    appItems = new Dictionary<string, SteamItemDescription>(StringComparer.OrdinalIgnoreCase);
                    _cache.Apps[item.AppId] = appItems;
                }

                if (appItems.TryGetValue(key, out var existing) &&
                    string.Equals(existing.Name, item.Name, StringComparison.Ordinal) &&
                    string.Equals(existing.Rarity, item.Rarity, StringComparison.Ordinal) &&
                    string.Equals(existing.RarityTier, item.RarityTier, StringComparison.Ordinal) &&
                    string.Equals(existing.Color, item.Color, StringComparison.Ordinal) &&
                    string.Equals(existing.IconUrl, item.IconUrl, StringComparison.Ordinal))
                {
                    continue;
                }

                item.ItemDefId = key;
                item.UpdatedAtUtc = DateTime.UtcNow;
                appItems[key] = item;
                updated.Add(item);
            }

            if (updated.Count > 0)
            {
                serializedSnapshot = JsonConvert.SerializeObject(_cache, Formatting.Indented);
            }
        }

        if (serializedSnapshot != null)
        {
            await SaveSnapshotAsync(serializedSnapshot).ConfigureAwait(false);
        }

        return updated;
    }

    public DropRecordDto Enrich(DropRecordDto record)
    {
        var appId = record.AppId ?? ExtractAppId(record.Game);
        if (appId is > 0 && TryGet(appId.Value, record.ItemDef, out var desc) && desc != null)
        {
            return record with
            {
                AppId = appId,
                ItemName = desc.Name,
                Rarity = desc.Rarity,
                RarityTier = desc.RarityTier,
                RarityColor = desc.Color,
                IconUrl = RarityClassifier.BuildIconUrl(desc.IconUrl)
            };
        }

        return record with
        {
            AppId = appId,
            RarityTier = string.IsNullOrWhiteSpace(record.RarityTier) ? "unknown" : record.RarityTier
        };
    }

    public List<SteamItemDescription> GetAllSnapshot()
    {
        lock (_cacheLock)
        {
            return _cache.Apps
                .OrderBy(kv => kv.Key)
                .SelectMany(kv => kv.Value.Values.OrderBy(v => v.ItemDefId, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public static uint? ExtractAppId(string? gameField)
    {
        if (string.IsNullOrWhiteSpace(gameField))
        {
            return null;
        }

        var match = LeadingAppIdRegex().Match(gameField.Trim());
        if (match.Success && uint.TryParse(match.Groups["appId"].Value, out var appId) && appId > 0)
        {
            return appId;
        }

        return null;
    }

    private async Task SaveSnapshotAsync(string json)
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(CacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = $"{CacheFilePath}.tmp";
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8).ConfigureAwait(false);
            File.Move(tempPath, CacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save ItemDescriptions.json");
        }
        finally
        {
            _saveLock.Release();
        }
    }
}
