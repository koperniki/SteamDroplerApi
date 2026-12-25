using System.Collections.Concurrent;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public class WorkerService
{
    private static int _serverRecordMod = 1;
    private int _nextOrderIndex;

    private readonly CancellationTokenSource _cts = new();
    private Task? _task;
    private MainConfig? _mainConfig;
    private readonly ConcurrentDictionary<string, AccountBotRunner> _dict = new();
    private readonly ILogger<WorkerService> _logger;
    private readonly AccountConfigService _accountConfigService;
    private readonly MainConfigService _mainConfigService;
    private readonly DashboardStateService _dashboardStateService;
    private readonly IBotSessionFactory _sessionFactory;
    private readonly IBotHostCallbacks _callbacks;

    public WorkerService(
        ILogger<WorkerService> logger,
        AccountConfigService accountConfigService,
        MainConfigService mainConfigService,
        DashboardStateService dashboardStateService,
        IBotSessionFactory sessionFactory,
        IBotHostCallbacks callbacks)
    {
        _logger = logger;
        _accountConfigService = accountConfigService;
        _mainConfigService = mainConfigService;
        _dashboardStateService = dashboardStateService;
        _sessionFactory = sessionFactory;
        _callbacks = callbacks;
    }

    public Task StartAsync()
    {
        _mainConfig = _mainConfigService.MainConfig;
        if (_mainConfig == null)
        {
            return Task.CompletedTask;
        }

        _task = RunWorkers(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _logger.LogInformation("Stopping all workers...");
        await _cts.CancelAsync();
        if (_task != null)
        {
            await _task;
        }
    }

    public string? GetActiveSessionId(string workerId)
    {
        return _dict.TryGetValue(workerId, out var runner) ? runner.ActiveSessionId : null;
    }

    private static int GetNextServerRecordMod()
    {
        var next = Interlocked.Increment(ref _serverRecordMod) & int.MaxValue;
        return next == 0 ? 1 : next;
    }

    private AccountBotRunner CreateRunner(Account account)
    {
        var orderIndex = Interlocked.Increment(ref _nextOrderIndex);
        return new AccountBotRunner(
            account,
            orderIndex,
            _mainConfig!,
            _sessionFactory,
            _callbacks,
            GetNextServerRecordMod);
    }

    private List<Account> OrderAccounts(IEnumerable<Account> source, RunOrder? order)
    {
        var list = source.ToList();
        switch (order ?? RunOrder.UpdateTimeAsc)
        {
            case RunOrder.UpdateTimeDesc:
                return list
                    .OrderByDescending(t => t.RunConfig.UpdateTime)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            case RunOrder.NameAsc:
                return list
                    .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            case RunOrder.NameDesc:
                return list
                    .OrderByDescending(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            case RunOrder.LastDropAsc:
                return list
                    .OrderBy(t => _dashboardStateService.GetLastDrop(t.Name)?.Timestamp ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

            case RunOrder.Random:
                var array = list.ToArray();
                Random.Shared.Shuffle(array);
                return array.ToList();

            case RunOrder.UpdateTimeAsc:
            default:
                return list
                    .OrderBy(t => t.RunConfig.UpdateTime)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
        }
    }

    private async Task RunWorkers(CancellationToken token)
    {
        var enabledAccounts = _accountConfigService.Accounts.Where(t => t.Config.IdleEnable);
        var accounts = OrderAccounts(enabledAccounts, _mainConfig!.RunOrder);

        MaFileSecretResolver? maFileResolver = null;
        if (accounts.Any(a => a.Config.AuthType == AuthType.MaFile))
        {
            maFileResolver = new MaFileSecretResolver(_mainConfig!.MapFileFolderAbsolutePath, _logger);
        }

        foreach (var account in accounts)
        {
            if (account.Config.AuthType == AuthType.MaFile)
            {
                if (!maFileResolver!.TryResolveSharedSecret(account.Name, out var sharedSecret, out var errorReason))
                {
                    account.Status = BotStatus.Error;
                    account.CurrentError = errorReason;
                    _logger.LogError("Skip starting bot for account {account}: {reason}", account.Name, errorReason);
                    continue;
                }

                account.Config.SharedSecret = sharedSecret;
            }

            var runner = CreateRunner(account);
            _dict[runner.ProxyId] = runner;
        }

        var effectiveOrder = _mainConfig!.RunOrder ?? RunOrder.UpdateTimeAsc;
        if (_mainConfig.DropOnceAndStop)
        {
            _logger.LogInformation("Starting {count} account(s) in DropOnceAndStop mode (no idling, RunOrder: {runOrder}).",
                _dict.Count, effectiveOrder);
        }
        else
        {
            _logger.LogInformation("Starting {count} account(s) for idling and drop (RunOrder: {runOrder}).",
                _dict.Count, effectiveOrder);
        }

        var allCompletedLogged = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var orderedRunners = _dict.Values.OrderBy(r => r.OrderIndex).ToList();
                foreach (var runner in orderedRunners)
                {
                    await runner.Do(token);
                }

                if (_mainConfig!.DropOnceAndStop && _dict.Count > 0 && _dict.Values.All(p => p.IsCompleted))
                {
                    if (!allCompletedLogged)
                    {
                        _logger.LogInformation("All accounts finished DropOnceAndStop.");
                        allCompletedLogged = true;
                    }
                }
                else
                {
                    allCompletedLogged = false;
                }

                await Task.Delay(1_000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogInformation("Worker loop cancelled, stopping active accounts");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unexpected error in worker loop");
        }

        _logger.LogInformation("Stopping active workers...");
        foreach (var pair in _dict)
        {
            try
            {
                await pair.Value.DisposeAsync();
                _logger.LogInformation("Account {account}: worker stopped.", pair.Value.Account.Name);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Account {account}: failed to stop worker cleanly.", pair.Value.Account.Name);
            }
        }
    }

    public async Task Reload(string workerId, string? expectedSessionId = null)
    {
        if (_dict.TryGetValue(workerId, out var runner))
        {
            if (runner.IsCompleted)
            {
                await runner.KillAsync();
                return;
            }

            await runner.ReloadAsync(expectedSessionId);
        }
    }

    public void MarkCompleted(string workerId)
    {
        if (_dict.TryGetValue(workerId, out var runner))
        {
            runner.MarkCompleted();
        }
    }

    public bool IsCompleted(string workerId)
    {
        return _dict.TryGetValue(workerId, out var runner) && runner.IsCompleted;
    }

    public async Task CleanupCompleted(string workerId)
    {
        if (_dict.TryGetValue(workerId, out var runner))
        {
            await runner.KillAsync();
        }
    }

    public async Task<bool> AddAppsToAccountAsync(string accountName, List<uint> appIds)
    {
        var runner = FindRunnerByAccountName(accountName);
        return runner != null && await runner.AddAppsAsync(appIds);
    }

    public async Task<bool> AddPackageToAccountAsync(string accountName, uint packageId)
    {
        var runner = FindRunnerByAccountName(accountName);
        return runner != null && await runner.AddPackageAsync(packageId);
    }

    public async Task AddAppsToAllAsync(List<uint> appIds)
    {
        foreach (var runner in _dict.Values)
        {
            await runner.AddAppsAsync(appIds);
        }
    }

    public async Task AddPackageToAllAsync(uint packageId)
    {
        foreach (var runner in _dict.Values)
        {
            await runner.AddPackageAsync(packageId);
        }
    }

    public void UpdateDropConfigForAll(List<DropConfig> dropConfig)
    {
        foreach (var runner in _dict.Values)
        {
            runner.UpdateDropConfig(dropConfig);
        }
    }

    public async Task<bool> ResetAndRestartAccountAsync(string accountName)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        var runner = FindRunnerByAccountName(accountName);
        if (runner != null)
        {
            await runner.ResetForRestartAsync();
            return true;
        }

        if (account.Config.IdleEnable && _mainConfig != null)
        {
            if (account.Config.AuthType == AuthType.MaFile)
            {
                var resolver = new MaFileSecretResolver(_mainConfig.MapFileFolderAbsolutePath, _logger);
                if (!resolver.TryResolveSharedSecret(account.Name, out var sharedSecret, out var errorReason))
                {
                    account.Status = BotStatus.Error;
                    account.CurrentError = errorReason;
                    return false;
                }

                account.Config.SharedSecret = sharedSecret;
            }

            account.Status = BotStatus.Starting;
            account.CurrentError = null;
            var newRunner = CreateRunner(account);
            _dict[newRunner.ProxyId] = newRunner;
            return true;
        }

        return true;
    }

    public async Task<(bool Ok, string? Error)> SetAccountEnabledAsync(string accountName, bool enabled)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return (false, "Account not found");
        }

        var runner = FindRunnerByAccountName(accountName);

        if (!enabled)
        {
            if (runner != null)
            {
                await runner.DisableAsync();
                _dict.TryRemove(runner.ProxyId, out _);
                await runner.DisposeAsync();
            }
            else
            {
                account.Status = BotStatus.Disabled;
                account.IsPlaying = false;
                account.CurrentError = null;
            }

            _logger.LogInformation("Account {account}: bot disabled.", account.Name);
            return (true, null);
        }

        if (_mainConfig == null)
        {
            return (false, "MainConfig is not loaded");
        }

        if (account.Config.AuthType == AuthType.MaFile)
        {
            var resolver = new MaFileSecretResolver(_mainConfig.MapFileFolderAbsolutePath, _logger);
            if (!resolver.TryResolveSharedSecret(account.Name, out var sharedSecret, out var errorReason))
            {
                account.Status = BotStatus.Error;
                account.CurrentError = errorReason;
                _logger.LogError("Account {account}: cannot enable bot — {reason}", account.Name, errorReason);
                return (false, errorReason);
            }

            account.Config.SharedSecret = sharedSecret;
        }

        account.CurrentError = null;
        account.Status = BotStatus.Starting;

        if (runner != null)
        {
            await runner.ResetForRestartAsync();
        }
        else
        {
            var newRunner = CreateRunner(account);
            _dict[newRunner.ProxyId] = newRunner;
        }

        _logger.LogInformation("Account {account}: bot enabled.", account.Name);
        return (true, null);
    }

    private AccountBotRunner? FindRunnerByAccountName(string accountName)
    {
        return _dict.Values.FirstOrDefault(p =>
            p.Account.Name.Equals(accountName, StringComparison.OrdinalIgnoreCase));
    }
}
