using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public class DropService
{
    private static readonly string AccountRunConfigPath =
        Path.Combine(ConfigsPathResolver.GetConfigsRoot(), "Accounts", "Run");

    private readonly ILogger<DropService> _logger;
    private readonly SteamDescriptionService _descriptionService;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);

    public DropService(ILogger<DropService> logger, SteamDescriptionService descriptionService)
    {
        _logger = logger;
        _descriptionService = descriptionService;
    }

    public async Task<List<DropRecordDto>> StoreDropResult(Account account, string dropResult)
    {
        var records = new List<DropRecordDto>();
        try
        {
            var items = JsonConvert.DeserializeObject<List<DropResult>>(dropResult);
            if (items is { Count: > 0 })
            {
                var lines = new List<string>(items.Count);
                var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                foreach (var item in items)
                {
                    var gameLabel = FormatGame(item.AppId);
                    _logger.LogInformation("Account {account}: item dropped! Game: {game}, ItemDef: {itemDefId}",
                        account.Name, gameLabel, item.ItemDefId);

                    var rawLine = $"{timestamp} | Game: {gameLabel} | ItemDef: {item.ItemDefId}";
                    lines.Add(rawLine);
                    records.Add(new DropRecordDto(timestamp, gameLabel, item.ItemDefId ?? string.Empty, rawLine));
                }

                await AppendDropLinesAsync(account.Name, lines).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to process or write drop result for account {account}", account.Name);
        }

        _logger.LogTrace("Drop on account {account}: {drop}", account.Name, dropResult);
        return records;
    }

    private string FormatGame(int appId)
    {
        if (appId > 0 &&
            _descriptionService.SteamDescriptions?.Apps.TryGetValue((uint)appId, out var desc) == true &&
            !string.IsNullOrWhiteSpace(desc.Name))
        {
            return $"{appId} ({desc.Name})";
        }

        return appId.ToString();
    }

    private async Task AppendDropLinesAsync(string accountName, IEnumerable<string> lines)
    {
        Directory.CreateDirectory(AccountRunConfigPath);
        var filePath = Path.Combine(AccountRunConfigPath, $"{accountName}.drop");

        var fileLock = _fileLocks.GetOrAdd(accountName, _ => new SemaphoreSlim(1, 1));
        await fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await File.AppendAllLinesAsync(filePath, lines, Encoding.UTF8).ConfigureAwait(false);
        }
        finally
        {
            fileLock.Release();
        }
    }
}
