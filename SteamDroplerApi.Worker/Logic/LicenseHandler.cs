using Serilog;
using SteamKit2;

namespace SteamDroplerApi.Worker.Logic;

public class LicenseHandler
{
    private readonly SteamClient _client;
    private readonly SteamWebHandler _steamWebHandler;
    private readonly AccountTracker _accountTracker;
    private readonly SemaphoreSlim _sendGate;
    private readonly ILogger _logger;
    private readonly SteamApps _steamApps;

    public LicenseHandler(SteamClient client, SteamWebHandler steamWebHandler, AccountTracker accountTracker, SemaphoreSlim sendGate, ILogger logger)
    {
        _client = client;
        _steamWebHandler = steamWebHandler;
        _accountTracker = accountTracker;
        _sendGate = sendGate;
        _logger = logger;
        _steamApps = _client.GetHandler<SteamApps>()!;
    }

    public async Task InitCheck()
    {
        _logger.Information("Try add license apps");
        await AddFreeLicenseApp(_accountTracker.Account.RunConfig.AppsToAdd);
        foreach (var packageId in _accountTracker.Account.RunConfig.PackagesToAdd)
        {
            await AddFreeLicensePackage(packageId);
        }

        await _accountTracker.ResetLicensesToAdd();
    }

    public async Task AddFreeLicenseApp(List<uint> gamesIds)
    {
        try
        {
            if (!gamesIds.Any())
            {
                return;
            }

            AsyncJob<SteamApps.FreeLicenseCallback> job;
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_client.IsConnected)
                {
                    return;
                }

                job = _steamApps.RequestFreeLicense(gamesIds);
            }
            finally
            {
                _sendGate.Release();
            }

            await job.ToLongRunningTask();
        }
        catch (Exception e)
        {
            _logger.Error(e, "Error while AddFreeLicenseApp");
        }
    }

    public async Task AddFreeLicensePackage(uint gamesId)
    {
        try
        {
            await _steamWebHandler.TryAddFreeLicensePackage(gamesId);
        }
        catch (Exception e)
        {
            _logger.Error(e, "Error while AddFreeLicensePackage");
        }
    }
}