using SteamDroplerApi.Core.Configs;

namespace SteamDroplerApi.Core.Models;

public sealed class AccountBotRunner : IAsyncDisposable
{
    public string ProxyId { get; } = Guid.NewGuid().ToString();
    public int OrderIndex { get; }
    public bool IsCompleted { get; private set; }
    public Account Account { get; }
    public string? ActiveSessionId => _session?.SessionId;
    public bool IsRunning => _session != null;

    private readonly MainConfig _mainConfig;
    private readonly IBotSessionFactory _sessionFactory;
    private readonly IBotHostCallbacks _callbacks;
    private readonly Func<int> _nextServerRecordMod;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private IBotSession? _session;

    public AccountBotRunner(
        Account account,
        int orderIndex,
        MainConfig mainConfig,
        IBotSessionFactory sessionFactory,
        IBotHostCallbacks callbacks,
        Func<int> nextServerRecordMod)
    {
        Account = account;
        OrderIndex = orderIndex;
        _mainConfig = mainConfig;
        _sessionFactory = sessionFactory;
        _callbacks = callbacks;
        _nextServerRecordMod = nextServerRecordMod;
    }

    public async Task Do(CancellationToken token)
    {
        if (_session != null || !CanBeRun())
        {
            return;
        }

        var started = false;
        await _lifecycleLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_session == null && CanBeRun())
            {
                Account.Status = BotStatus.Starting;
                Account.CurrentError = null;
                _session = _sessionFactory.CreateAndStart(
                    ProxyId,
                    Account,
                    _nextServerRecordMod(),
                    _mainConfig,
                    _callbacks);
                started = true;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (started)
        {
            await _callbacks.OnStatusChangedAsync(Account, BotStatus.Starting).ConfigureAwait(false);
            if (_mainConfig.StartTimeOut > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(_mainConfig.StartTimeOut), token).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> AddAppsAsync(List<uint> appIds)
    {
        var session = _session;
        if (session == null)
        {
            return false;
        }

        await session.AddAppsAsync(appIds).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> AddPackageAsync(uint packageId)
    {
        var session = _session;
        if (session == null)
        {
            return false;
        }

        await session.AddPackageAsync(packageId).ConfigureAwait(false);
        return true;
    }

    public void UpdateDropConfig(List<DropConfig> dropConfig)
    {
        _session?.UpdateDropConfig(dropConfig);
    }

    private bool CanBeRun()
    {
        if (IsCompleted || !Account.Config.IdleEnable)
        {
            return false;
        }

        var hasNoError = Account.RunConfig.LastLoginErrorTime == null ||
                         Account.RunConfig.LastLoginErrorTime +
                         TimeSpan.FromSeconds(_mainConfig.CoolDownAfterLoginError) <
                         DateTime.UtcNow;
        return hasNoError;
    }

    public void MarkCompleted()
    {
        IsCompleted = true;
        Account.IsPlaying = false;
    }

    public async Task DisableAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IsCompleted = false;
            Account.IsPlaying = false;
            Account.CurrentError = null;
            Account.Status = BotStatus.Disabled;
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ResetForRestartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IsCompleted = false;
            Account.IsPlaying = false;
            Account.CurrentError = null;
            Account.Status = Account.Config.IdleEnable ? BotStatus.Starting : BotStatus.Disabled;
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task KillAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ReloadAsync(string? expectedSessionId = null)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (expectedSessionId != null &&
                _session != null &&
                !string.Equals(_session.SessionId, expectedSessionId, StringComparison.Ordinal))
            {
                return;
            }

            Account.IsPlaying = false;
            await StopSessionCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopSessionCoreAsync()
    {
        var session = _session;
        _session = null;
        if (session != null)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
