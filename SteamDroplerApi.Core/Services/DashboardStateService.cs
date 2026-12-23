using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public sealed partial class DashboardStateService
{
    private const int MaxLogLinesPerAccount = 500;

    private static readonly string AccountRunConfigPath =
        Path.Combine(ConfigsPathResolver.GetConfigsRoot(), "Accounts", "Run");

    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _workerLogs =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, int> _dropCounts =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DropRecordDto?> _lastDrops =
        new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<ts>.+?)\s*\|\s*Game:\s*(?<game>.+?)\s*\|\s*ItemDef:\s*(?<item>.+?)\s*$")]
    private static partial Regex DropLineRegex();

    public void InitializeDropsForAccounts(IEnumerable<string> accountNames)
    {
        foreach (var name in accountNames)
        {
            RefreshDropsFromDisk(name);
        }
    }

    public void RefreshDropsFromDisk(string accountName)
    {
        var drops = ReadDropsFromDisk(accountName);
        _dropCounts[accountName] = drops.Count;
        _lastDrops[accountName] = drops.Count > 0 ? drops[^1] : null;
    }

    public List<DropRecordDto> GetDrops(string accountName)
    {
        var drops = ReadDropsFromDisk(accountName);
        _dropCounts[accountName] = drops.Count;
        _lastDrops[accountName] = drops.Count > 0 ? drops[^1] : null;
        drops.Reverse(); // newest first for UI
        return drops;
    }

    public (int AccountCount, int TotalCount) RecordNewDrop(string accountName, DropRecordDto drop)
    {
        var accountCount = _dropCounts.AddOrUpdate(accountName, 1, (_, current) => current + 1);
        _lastDrops[accountName] = drop;
        return (accountCount, GetTotalDropCount());
    }

    public int GetTotalDropCount() => _dropCounts.Values.Sum();

    public int GetDropCount(string accountName) =>
        _dropCounts.TryGetValue(accountName, out var count) ? count : 0;

    public DropRecordDto? GetLastDrop(string accountName) =>
        _lastDrops.TryGetValue(accountName, out var drop) ? drop : null;

    public void AppendWorkerLog(string accountName, string line)
    {
        var queue = _workerLogs.GetOrAdd(accountName, _ => new ConcurrentQueue<string>());
        queue.Enqueue(line);
        while (queue.Count > MaxLogLinesPerAccount && queue.TryDequeue(out _))
        {
        }
    }

    public List<string> GetWorkerLogs(string accountName)
    {
        return _workerLogs.TryGetValue(accountName, out var queue)
            ? queue.ToList()
            : [];
    }

    public void ClearWorkerLogs(string accountName)
    {
        if (_workerLogs.TryGetValue(accountName, out var queue))
        {
            while (queue.TryDequeue(out _))
            {
            }
        }
    }

    public AccountDashboardDto BuildAccountDto(Account account)
    {
        var error = account.Status == BotStatus.Error
            ? (account.CurrentError ?? account.RunConfig.LoginErrorReason ?? account.RunConfig.ErrorReason)
            : null;

        return new AccountDashboardDto(
            Name: account.Name,
            SteamId: account.RunConfig.SteamId?.ToString(),
            Status: account.Status.ToString(),
            IdleEnable: account.Config.IdleEnable,
            LastDrop: GetLastDrop(account.Name),
            DropCount: GetDropCount(account.Name),
            Error: string.IsNullOrWhiteSpace(error) ? null : error,
            OwnedApps: account.RunConfig.OwnedApps,
            NotOwnedApps: account.RunConfig.NotOwnedApps);
    }

    public DashboardSummaryDto BuildSummary(IReadOnlyList<Account> accounts)
    {
        var dtos = accounts.Select(BuildAccountDto).ToList();
        var idleBots = accounts.Count(a => a.Status == BotStatus.Idle);
        var errorBots = accounts.Count(a => a.Status == BotStatus.Error);
        var completedBots = accounts.Count(a => a.Status == BotStatus.DropOnceAndStop);
        var disabledBots = accounts.Count(a => a.Status == BotStatus.Disabled);
        var activeBots = accounts.Count(a => a.Status is BotStatus.Starting or BotStatus.Connecting or BotStatus.LoggingIn or BotStatus.CheckingGames or BotStatus.TryDrop or BotStatus.Idle);

        return new DashboardSummaryDto(
            TotalBots: accounts.Count,
            IdleBots: idleBots,
            ActiveBots: activeBots,
            ErrorBots: errorBots,
            CompletedBots: completedBots,
            DisabledBots: disabledBots,
            TotalDrops: GetTotalDropCount(),
            Accounts: dtos);
    }

    public static DropRecordDto ParseDropLine(string line)
    {
        var match = DropLineRegex().Match(line);
        if (match.Success)
        {
            return new DropRecordDto(
                Timestamp: match.Groups["ts"].Value.Trim(),
                Game: match.Groups["game"].Value.Trim(),
                ItemDef: match.Groups["item"].Value.Trim(),
                RawLine: line);
        }

        return new DropRecordDto(string.Empty, string.Empty, string.Empty, line);
    }

    private static List<DropRecordDto> ReadDropsFromDisk(string accountName)
    {
        var filePath = Path.Combine(AccountRunConfigPath, $"{accountName}.drop");
        if (!File.Exists(filePath))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var list = new List<DropRecordDto>();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    list.Add(ParseDropLine(line));
                }
            }

            return list;
        }
        catch
        {
            return [];
        }
    }
}
