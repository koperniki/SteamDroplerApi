using System.Collections.Concurrent;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public class WorkerService
{

    private readonly CancellationTokenSource _cts = new();
    private Task? _task;
    private MainConfig? _mainConfig;
    private readonly ConcurrentDictionary<string, AccountDomainWorkerProxy> _dict = new();
    private readonly ILogger<WorkerService> _logger;
    private readonly AccountConfigService _accountConfigService;
    private readonly MainConfigService _mainConfigService;

    public WorkerService(ILogger<WorkerService> logger,
        AccountConfigService accountConfigService,
        MainConfigService mainConfigService)
    {
        _logger = logger;
        _accountConfigService = accountConfigService;
        _mainConfigService = mainConfigService;
       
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

    public Task WorkerConnected(string workerId, string connectionId)
    {
        if (_dict.TryGetValue(workerId, out var proxy))
        {
            proxy.WorkerConnected(connectionId);
        }
        return Task.CompletedTask;
    }

    public Task<Account?> GetAccount(string workerId)
    {
        if (_dict.TryGetValue(workerId, out var proxy))
        {
            return Task.FromResult<Account?>(proxy.Account);
        }
        return Task.FromResult<Account?>(null);
    }

    private async Task RunWorkers(CancellationToken token)
    {
        var accounts = _accountConfigService.Accounts
            .Where(t => t.Config.IdleEnable)
            .OrderBy(t => t.RunConfig.UpdateTime).ToList();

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

            var proxy = new AccountDomainWorkerProxy(account, _mainConfig!);
            _dict[proxy.ProxyId] = proxy;
        }

        if (_mainConfig!.DropOnceAndStop)
        {
            _logger.LogInformation("Starting {count} account(s) in DropOnceAndStop mode (no idling).", _dict.Count);
        }
        else
        {
            _logger.LogInformation("Starting {count} account(s) for idling and drop.", _dict.Count);
        }

        var allCompletedLogged = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                foreach (var pair in _dict)
                {
                    await pair.Value.Do(token);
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
                await pair.Value.Kill();
                _logger.LogInformation("Account {account}: worker stopped.", pair.Value.Account.Name);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Account {account}: failed to stop worker cleanly.", pair.Value.Account.Name);
            }
        }
        
    }

    public async Task Reload(string workerId, string? expectedConnectionId = null)
    {
        if (_dict.TryGetValue(workerId, out var proxy))
        {
            if (proxy.IsCompleted)
            {
                await proxy.Kill();
                return;
            }

            await proxy.Reload(expectedConnectionId);
        }
    }

    public void MarkCompleted(string workerId)
    {
        if (_dict.TryGetValue(workerId, out var proxy))
        {
            proxy.MarkCompleted();
        }
    }

    public bool IsCompleted(string workerId)
    {
        return _dict.TryGetValue(workerId, out var proxy) && proxy.IsCompleted;
    }

    public async Task CleanupCompleted(string workerId)
    {
        if (_dict.TryGetValue(workerId, out var proxy))
        {
            await proxy.Kill();
        }
    }

    public string? GetConnectionIdByAccountName(string accountName)
    {
        var proxy = _dict.Values.FirstOrDefault(p =>
            p.Account.Name.Equals(accountName, StringComparison.OrdinalIgnoreCase));
        return proxy?.ConnectionId;
    }

    public async Task<bool> ResetAndRestartAccountAsync(string accountName)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        var proxy = _dict.Values.FirstOrDefault(p =>
            p.Account.Name.Equals(accountName, StringComparison.OrdinalIgnoreCase));

        if (proxy != null)
        {
            await proxy.ResetForRestartAsync();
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
            var newProxy = new AccountDomainWorkerProxy(account, _mainConfig);
            _dict[newProxy.ProxyId] = newProxy;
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

        var proxy = _dict.Values.FirstOrDefault(p =>
            p.Account.Name.Equals(accountName, StringComparison.OrdinalIgnoreCase));

        if (!enabled)
        {
            if (proxy != null)
            {
                await proxy.DisableAsync();
                _dict.TryRemove(proxy.ProxyId, out _);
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

        if (proxy != null)
        {
            await proxy.ResetForRestartAsync();
        }
        else
        {
            var newProxy = new AccountDomainWorkerProxy(account, _mainConfig);
            _dict[newProxy.ProxyId] = newProxy;
        }

        _logger.LogInformation("Account {account}: bot enabled.", account.Name);
        return (true, null);
    }
}