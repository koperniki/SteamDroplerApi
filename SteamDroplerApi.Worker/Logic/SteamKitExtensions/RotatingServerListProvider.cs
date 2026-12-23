using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Serilog;
using SteamKit2;
using SteamKit2.Discovery;

namespace SteamDroplerApi.Worker.Logic.SteamKitExtensions;

public sealed class RotatingServerListProvider : IServerListProvider
{
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromHours(6);
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly int _serverRecordMod;
    private readonly string _cacheFilePath;
    private readonly TimeSpan _cacheTtl;
    private DateTime _lastServerListRefresh = DateTime.UtcNow;

    public RotatingServerListProvider(int serverRecordMod, string? cacheFilePath = null, TimeSpan? cacheTtl = null)
    {
        _serverRecordMod = serverRecordMod;
        _cacheFilePath = cacheFilePath ?? Path.Combine(AppContext.BaseDirectory, "servers_list.json");
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    public DateTime LastServerListRefresh => _lastServerListRefresh;

    public async Task<IEnumerable<ServerRecord>> FetchServerListAsync()
    {
        var servers = TryReadCache(out var cacheTimestamp);
        var hasWebSocketServers = servers.Any(s => s.ProtocolTypes.HasFlag(ProtocolTypes.WebSocket));

        if (servers.Count == 0 || !hasWebSocketServers || DateTime.UtcNow - cacheTimestamp >= _cacheTtl)
        {
            await RefreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                // Re-check cache in case another thread/worker refreshed it while we waited.
                servers = TryReadCache(out cacheTimestamp);
                hasWebSocketServers = servers.Any(s => s.ProtocolTypes.HasFlag(ProtocolTypes.WebSocket));
                if (servers.Count == 0 || !hasWebSocketServers || DateTime.UtcNow - cacheTimestamp >= _cacheTtl)
                {
                    var fetched = await FetchFromSteamDirectoryAsync().ConfigureAwait(false);
                    if (fetched.Count > 0)
                    {
                        servers = fetched;
                        TryWriteCache(servers);
                        _lastServerListRefresh = DateTime.UtcNow;
                    }
                }
            }
            finally
            {
                RefreshLock.Release();
            }
        }

        var wsServers = servers.Where(s => s.ProtocolTypes.HasFlag(ProtocolTypes.WebSocket)).ToList();
        if (wsServers.Count == 0)
        {
            return [];
        }

        _lastServerListRefresh = DateTime.UtcNow;
        return RotateServers(wsServers, _serverRecordMod);
    }

    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var list = endpoints.Distinct().ToList();
        if (list.Count > 0)
        {
            TryWriteCache(list);
            _lastServerListRefresh = DateTime.UtcNow;
        }

        return Task.CompletedTask;
    }

    private static async Task<List<ServerRecord>> FetchFromSteamDirectoryAsync()
    {
        try
        {
            const string url = "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0&format=json";
            using var httpResponse = await HttpClient.GetAsync(url).ConfigureAwait(false);
            httpResponse.EnsureSuccessStatusCode();

            await using var stream = await httpResponse.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("response", out var responseElem))
            {
                Log.Logger.Warning("SteamDirectory GetCMListForConnect returned no response object");
                return [];
            }

            if (responseElem.TryGetProperty("success", out var successElem) && !successElem.GetBoolean())
            {
                var message = responseElem.TryGetProperty("message", out var msgElem) ? msgElem.GetString() : "unknown";
                Log.Logger.Warning("SteamDirectory GetCMListForConnect returned failure: {Message}", message);
                return [];
            }

            if (!responseElem.TryGetProperty("serverlist", out var serverListElem) ||
                serverListElem.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var records = new List<ServerRecord>(serverListElem.GetArrayLength());

            foreach (var child in serverListElem.EnumerateArray())
            {
                var endpoint = child.TryGetProperty("endpoint", out var epElem) ? epElem.GetString() : null;
                var type = child.TryGetProperty("type", out var typeElem) ? typeElem.GetString() : null;
                if (string.IsNullOrWhiteSpace(endpoint) || !string.Equals(type, "websockets", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                records.Add(ServerRecord.CreateWebSocketServer(endpoint));
            }

            var distinct = records.Distinct().ToList();
            Log.Logger.Information("Loaded {Count} WebSocket CM servers from SteamDirectory", distinct.Count);
            return distinct;
        }
        catch (Exception ex)
        {
            Log.Logger.Warning(ex, "Failed to load WebSocket CM server list from SteamDirectory");
            return [];
        }
    }

    private static IReadOnlyList<ServerRecord> RotateServers(IReadOnlyCollection<ServerRecord> servers, int serverRecordMod)
    {
        var sorted = servers
            .OrderBy(r => r.GetHost(), StringComparer.Ordinal)
            .ThenBy(r => r.GetPort())
            .ThenBy(r => (int)r.ProtocolTypes)
            .ToList();

        if (sorted.Count <= 1)
        {
            return sorted;
        }

        var offset = (int)((uint)serverRecordMod % (uint)sorted.Count);
        if (offset == 0)
        {
            return sorted;
        }

        var rotated = new List<ServerRecord>(sorted.Count);
        rotated.AddRange(sorted.Skip(offset));
        rotated.AddRange(sorted.Take(offset));
        return rotated;
    }

    private List<ServerRecord> TryReadCache(out DateTime timestampUtc)
    {
        timestampUtc = DateTime.MinValue;
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return [];
            }

            using var stream = new FileStream(_cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var payload = JsonSerializer.Deserialize<CachedServerList>(stream);
            if (payload?.Servers is not { Count: > 0 })
            {
                return [];
            }

            timestampUtc = payload.UpdatedAtUtc;
            return payload.Servers
                .Where(s => !string.IsNullOrWhiteSpace(s.Host) && s.Port > 0 && s.Protocols != 0)
                .Select(s => ServerRecord.CreateServer(s.Host, s.Port, (ProtocolTypes)s.Protocols))
                .Distinct()
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Unable to read server list cache from {Path}", _cacheFilePath);
            return [];
        }
    }

    private void TryWriteCache(IReadOnlyCollection<ServerRecord> servers)
    {
        try
        {
            var directory = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var payload = new CachedServerList
            {
                UpdatedAtUtc = DateTime.UtcNow,
                Servers = servers.Select(s => new CachedServerEntry
                {
                    Host = s.GetHost(),
                    Port = s.GetPort(),
                    Protocols = (int)s.ProtocolTypes
                }).ToList()
            };

            var tempPath = $"{_cacheFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(payload));
            File.Move(tempPath, _cacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Logger.Debug(ex, "Unable to write server list cache to {Path}", _cacheFilePath);
        }
    }

    private sealed class CachedServerList
    {
        public DateTime UpdatedAtUtc { get; set; }
        public List<CachedServerEntry> Servers { get; set; } = [];
    }

    private sealed class CachedServerEntry
    {
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public int Protocols { get; set; }
    }
}
