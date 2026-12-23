using Microsoft.AspNetCore.Mvc;
using SteamDroplerApi.Core.Services;

namespace SteamDroplerApi.Controllers;

[Controller]
[Route("/api/[controller]")]
public class LicensingController : Controller
{
    private readonly ILogger<LicensingController> _logger;
    private readonly WorkerService _workerService;
    private readonly AccountConfigService _accountConfigService;

    public LicensingController(
        ILogger<LicensingController> logger,
        WorkerService workerService,
        AccountConfigService accountConfigService)
    {
        _logger = logger;
        _workerService = workerService;
        _accountConfigService = accountConfigService;
    }

    [HttpPost("addApps")]
    public async Task AddApps(List<uint> apps)
    {
        await _accountConfigService.AddApps(apps);
        await _workerService.AddAppsToAllAsync(apps);
    }

    [HttpPost("addPackage")]
    public async Task AddPackage(uint packageId)
    {
        await _accountConfigService.AddPackage(packageId);
        await _workerService.AddPackageToAllAsync(packageId);
    }
}
