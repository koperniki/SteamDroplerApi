using Microsoft.Extensions.Hosting;

namespace SteamDroplerApi.Core.Services;

public class StartupService : IHostedService
{
    private readonly ILogger<StartupService> _logger;
    private readonly MainConfigService _mainConfigService;
    private readonly AccountConfigService _accountConfigService;
    private readonly SteamDescriptionService _descriptionService;
    private readonly ItemDescriptionService _itemDescriptionService;
    private readonly ItemInventorySyncService _itemInventorySyncService;
    private readonly GoogleSheetsService _googleSheetsService;
    private readonly WorkerService _workerService;
    private readonly DashboardStateService _dashboardStateService;
    private readonly ConsoleDashboardService _consoleDashboardService;

    public StartupService(ILogger<StartupService> logger, MainConfigService mainConfigService,
        AccountConfigService accountConfigService, SteamDescriptionService descriptionService,
        ItemDescriptionService itemDescriptionService, ItemInventorySyncService itemInventorySyncService,
        GoogleSheetsService googleSheetsService, WorkerService workerService,
        DashboardStateService dashboardStateService, ConsoleDashboardService consoleDashboardService)
    {
        _logger = logger;
        _mainConfigService = mainConfigService;
        _accountConfigService = accountConfigService;
        _descriptionService = descriptionService;
        _itemDescriptionService = itemDescriptionService;
        _itemInventorySyncService = itemInventorySyncService;
        _googleSheetsService = googleSheetsService;
        _workerService = workerService;
        _dashboardStateService = dashboardStateService;
        _consoleDashboardService = consoleDashboardService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var (localUrl, lanUrl) = NetworkAddressHelper.GetWebUiUrls();
        _logger.LogInformation("SteamDroplerApi by koperniki.");
        if (!string.IsNullOrEmpty(lanUrl))
        {
            _logger.LogInformation("Web UI: {localUrl} | LAN: {lanUrl} (Swagger: {localUrl}/swagger)", localUrl, lanUrl, localUrl);
        }
        else
        {
            _logger.LogInformation("Web UI: {localUrl} (Swagger: {localUrl}/swagger)", localUrl, localUrl);
        }
        _logger.LogInformation("Press [CTRL]+C to exit");
        
        await _mainConfigService.ReadMainConfig();
        if (_mainConfigService.MainConfig == null)
        {
            return;
        }

        await _accountConfigService.ReadAccounts();
        await _itemDescriptionService.StartAsync();
        _dashboardStateService.InitializeDropsForAccounts(_accountConfigService.Accounts.Select(a => a.Name));
        await _descriptionService.StartAsync();
        //await _googleSheetsService.StartAsync();
        await _workerService.StartAsync();
        await _itemInventorySyncService.StartAsync();
        await _consoleDashboardService.StartAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _consoleDashboardService.StopAsync();
        await _itemInventorySyncService.StopAsync();
        await _workerService.StopAsync();
    }
}