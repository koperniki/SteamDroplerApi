using Microsoft.Extensions.Hosting;

namespace SteamDroplerApi.Core.Services;

public class StartupService : IHostedService
{
    private readonly ILogger<StartupService> _logger;
    private readonly MainConfigService _mainConfigService;
    private readonly AccountConfigService _accountConfigService;
    private readonly SteamDescriptionService _descriptionService;
    private readonly GoogleSheetsService _googleSheetsService;
    private readonly WorkerService _workerService;
    private readonly DashboardStateService _dashboardStateService;
    private readonly ConsoleDashboardService _consoleDashboardService;

    public StartupService(ILogger<StartupService> logger, MainConfigService mainConfigService,
        AccountConfigService accountConfigService, SteamDescriptionService descriptionService,
        GoogleSheetsService googleSheetsService, WorkerService workerService,
        DashboardStateService dashboardStateService, ConsoleDashboardService consoleDashboardService)
    {
        _logger = logger;
        _mainConfigService = mainConfigService;
        _accountConfigService = accountConfigService;
        _descriptionService = descriptionService;
        _googleSheetsService = googleSheetsService;
        _workerService = workerService;
        _dashboardStateService = dashboardStateService;
        _consoleDashboardService = consoleDashboardService;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("SteamDroplerApi by koperniki.");
        _logger.LogInformation("API running on http://localhost:7832 (Swagger: /swagger)");
        _logger.LogInformation("Press [CTRL]+C to exit");
        
        await _mainConfigService.ReadMainConfig();
        await _accountConfigService.ReadAccounts();
        _dashboardStateService.InitializeDropsForAccounts(_accountConfigService.Accounts.Select(a => a.Name));
        await _descriptionService.StartAsync();
        //await _googleSheetsService.StartAsync();
        await _workerService.StartAsync();
        await _consoleDashboardService.StartAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _consoleDashboardService.StopAsync();
        await _workerService.StopAsync();
    }
}