using System.Net;
using Serilog;
using Serilog.Core;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Core.Services;
using SteamDroplerApi.Worker.Logic;
using SteamKit2;

namespace SteamDroplerApi.Worker;

public sealed class SteamBotSessionFactory : IBotSessionFactory
{
    private static int _debugLogRegistered;

    public IBotSession CreateAndStart(
        string workerId,
        Account account,
        int serverRecordMod,
        MainConfig mainConfig,
        IBotHostCallbacks callbacks,
        IWebProxy? proxy = null)
    {
        EnsureGlobalDebugLogRegistered();
        return new SteamBotSession(workerId, account, serverRecordMod, mainConfig, callbacks, proxy);
    }

    private static void EnsureGlobalDebugLogRegistered()
    {
        if (Interlocked.Exchange(ref _debugLogRegistered, 1) != 0)
        {
            return;
        }

        DebugLog.Enabled = true;
        DebugLog.ClearListeners();
        DebugLog.AddListener((category, msg) =>
        {
            if (msg.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("OperationCanceledException", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (msg.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Time out", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Assertion", StringComparison.OrdinalIgnoreCase))
            {
                Log.Logger.Warning("[SteamKit/{Category}] {Message}", category, msg);
            }
        });
    }
}

public sealed class SteamBotSession : IBotSession
{
    private readonly DirectWorkerLogSink _logSink;
    private readonly Logger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SteamMachine _machine;
    private int _stopped;

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public Account Account { get; }
    public Task RunTask { get; }

    public SteamBotSession(
        string workerId,
        Account account,
        int serverRecordMod,
        MainConfig mainConfig,
        IBotHostCallbacks callbacks,
        IWebProxy? proxy = null)
    {
        Account = account;
        _logSink = new DirectWorkerLogSink(account, callbacks);

        var loggerBuilder = new LoggerConfiguration()
            .WriteTo.Sink(_logSink);
        if (mainConfig.LogWorker)
        {
            var workerLogPath = Path.Combine(ConfigsPathResolver.GetLogsRoot(), $"{account.Name}.log.txt");
            loggerBuilder.WriteTo.File(workerLogPath, rollingInterval: RollingInterval.Day);
        }

        _logger = loggerBuilder.CreateLogger();
        _logger.Information("Start machine");

        var tracker = new AccountTracker(workerId, account, callbacks, _logger);
        _machine = new SteamMachine(
            tracker,
            serverRecordMod,
            mainConfig,
            _logger,
            proxy,
            onCompleted: () => _ = _cts.CancelAsync());

        RunTask = _machine.Start(_cts.Token);
    }

    public Task AddAppsAsync(List<uint> appIds)
    {
        _logger.Information("Try to add apps {ids}", appIds);
        return _machine.LicenseHandler.AddFreeLicenseApp(appIds);
    }

    public Task AddPackageAsync(uint packageId)
    {
        _logger.Information("Try to add package {id}", packageId);
        return _machine.LicenseHandler.AddFreeLicensePackage(packageId);
    }

    public void UpdateDropConfig(List<DropConfig> dropConfig)
    {
        _logger.Information("Received updated DropConfig ({count} entries)", dropConfig.Count);
        _machine.UpdateDropConfig(dropConfig);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        _logger.Information("Try to stop steam machine");
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        await _machine.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _machine.DisposeAsync().ConfigureAwait(false);
        _logger.Dispose();
        await _logSink.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
