using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Core.Services;

namespace SteamDroplerApi.Controllers;

public sealed record CreateAccountRequest(
    string Name,
    string Password,
    string? AuthType,
    string? SharedSecret,
    bool IdleEnable = true);
public sealed record AddAppsRequest(List<uint> AppIds);
public sealed record AddPackageRequest(uint PackageId);
public sealed record SetEnabledRequest(bool Enabled);
public sealed record UpdateDropConfigRequest(List<DropConfig> DropConfig);
public sealed record DropConfigResponse(List<DropConfig> DropConfig, int DefaultCheckItemDropCooldown, Dictionary<uint, string> GameNames);

[ApiController]
[Route("/api/[controller]")]
public class AccountController : ControllerBase
{
    private readonly ILogger<AccountController> _logger;
    private readonly AccountConfigService _accountConfigService;
    private readonly MainConfigService _mainConfigService;
    private readonly SteamDescriptionService _descriptionService;
    private readonly ItemDescriptionService _itemDescriptionService;
    private readonly DashboardStateService _dashboardStateService;
    private readonly WorkerService _workerService;
    private readonly IHubContext<WorkerHub, IWorkerHub> _workerHub;
    private readonly IHubContext<UiHub, IUiHubClient> _uiHub;

    public AccountController(
        ILogger<AccountController> logger,
        AccountConfigService accountConfigService,
        MainConfigService mainConfigService,
        SteamDescriptionService descriptionService,
        ItemDescriptionService itemDescriptionService,
        DashboardStateService dashboardStateService,
        WorkerService workerService,
        IHubContext<WorkerHub, IWorkerHub> workerHub,
        IHubContext<UiHub, IUiHubClient> uiHub)
    {
        _logger = logger;
        _accountConfigService = accountConfigService;
        _mainConfigService = mainConfigService;
        _descriptionService = descriptionService;
        _itemDescriptionService = itemDescriptionService;
        _dashboardStateService = dashboardStateService;
        _workerService = workerService;
        _workerHub = workerHub;
        _uiHub = uiHub;
    }

    [HttpGet]
    public ActionResult<List<Account>> Get()
    {
        return Ok(_accountConfigService.Accounts.ToList());
    }

    [HttpPost]
    public async Task<ActionResult<AccountDashboardDto>> CreateAccount([FromBody] CreateAccountRequest request)
    {
        if (request == null)
        {
            return BadRequest("Request body is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest("Логин Steam (Name) обязателен.");
        }

        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest("Пароль (Password) обязателен.");
        }

        var authTypeRaw = string.IsNullOrWhiteSpace(request.AuthType) ? nameof(AuthType.WithSecretKey) : request.AuthType.Trim();
        if (!Enum.TryParse<AuthType>(authTypeRaw, ignoreCase: true, out var authType))
        {
            return BadRequest($"Неизвестный AuthType: '{request.AuthType}'. Допустимые значения: WithSecretKey, MaFile, Device, Console.");
        }

        var sharedSecret = string.IsNullOrWhiteSpace(request.SharedSecret) ? null : request.SharedSecret.Trim();
        if (authType == AuthType.WithSecretKey && string.IsNullOrEmpty(sharedSecret))
        {
            return BadRequest("Для AuthType = WithSecretKey необходимо указать SharedSecret.");
        }

        var config = new AccountConfig
        {
            Password = request.Password,
            AuthType = authType,
            SharedSecret = authType == AuthType.WithSecretKey ? sharedSecret : null,
            IdleEnable = request.IdleEnable
        };

        var (ok, account, error) = await _accountConfigService.CreateAccountAsync(request.Name, config);
        if (!ok || account == null)
        {
            return BadRequest(error ?? "Не удалось создать аккаунт.");
        }

        if (config.IdleEnable)
        {
            await _workerService.SetAccountEnabledAsync(account.Name, true);
        }

        var dto = _dashboardStateService.BuildAccountDto(account);
        await _uiHub.Clients.All.AccountUpdated(dto);
        return Ok(dto);
    }

    [HttpGet("dashboard")]
    public ActionResult<DashboardSummaryDto> GetDashboard()
    {
        return Ok(_dashboardStateService.BuildSummary(_accountConfigService.Accounts));
    }

    [HttpGet("itemDescriptions")]
    public ActionResult<List<SteamItemDescription>> GetItemDescriptions()
    {
        return Ok(_itemDescriptionService.GetAllSnapshot());
    }

    [HttpGet("{accountId}")]
    public ActionResult<Account> GetAccount(string accountId)
    {
        var account = _accountConfigService.FindAccount(accountId);
        return account == null ? NotFound() : Ok(account);
    }

    [HttpGet("{accountName}/drops")]
    public ActionResult<List<DropRecordDto>> GetDrops(string accountName)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        return Ok(_dashboardStateService.GetDrops(account.Name));
    }

    [HttpGet("{accountName}/logs")]
    public ActionResult<List<string>> GetLogs(string accountName)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        return Ok(_dashboardStateService.GetWorkerLogs(account.Name));
    }

    [HttpPost("{accountName}/addApps")]
    public async Task<IActionResult> AddApps(string accountName, [FromBody] AddAppsRequest request)
    {
        if (request?.AppIds == null || request.AppIds.Count == 0)
        {
            return BadRequest("AppIds must not be empty.");
        }

        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        await _accountConfigService.AddAppsToAccount(account.Name, request.AppIds);
        var connectionId = _workerService.GetConnectionIdByAccountName(account.Name);
        if (!string.IsNullOrEmpty(connectionId))
        {
            await _workerHub.Clients.Client(connectionId).AddApps(request.AppIds);
        }

        _logger.LogInformation("Account {account}: queued free license apps [{apps}]",
            account.Name, string.Join(", ", request.AppIds));
        return Ok(new { account = account.Name, appIds = request.AppIds, sentToActiveWorker = !string.IsNullOrEmpty(connectionId) });
    }

    [HttpPost("{accountName}/addPackage")]
    public async Task<IActionResult> AddPackage(string accountName, [FromBody] AddPackageRequest request)
    {
        if (request == null || request.PackageId == 0)
        {
            return BadRequest("PackageId must be positive.");
        }

        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        await _accountConfigService.AddPackageToAccount(account.Name, request.PackageId);
        var connectionId = _workerService.GetConnectionIdByAccountName(account.Name);
        if (!string.IsNullOrEmpty(connectionId))
        {
            await _workerHub.Clients.Client(connectionId).AddPackage(request.PackageId);
        }

        _logger.LogInformation("Account {account}: queued free license package {packageId}",
            account.Name, request.PackageId);
        return Ok(new { account = account.Name, packageId = request.PackageId, sentToActiveWorker = !string.IsNullOrEmpty(connectionId) });
    }

    [HttpPost("{accountName}/resetAndRelogin")]
    public async Task<IActionResult> ResetAndRelogin(string accountName)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        _logger.LogInformation("Account {account}: clearing Run JSON and restarting worker...", account.Name);
        _accountConfigService.ResetAccountRunConfig(account.Name);
        _dashboardStateService.ClearWorkerLogs(account.Name);
        await _workerService.ResetAndRestartAccountAsync(account.Name);
        await _uiHub.Clients.All.AccountUpdated(_dashboardStateService.BuildAccountDto(account));

        return Ok(_dashboardStateService.BuildAccountDto(account));
    }

    [HttpPost("{accountName}/setEnabled")]
    public async Task<IActionResult> SetEnabled(string accountName, [FromBody] SetEnabledRequest request)
    {
        var account = _accountConfigService.FindAccount(accountName);
        if (account == null)
        {
            return NotFound();
        }

        await _accountConfigService.SetIdleEnableAsync(account.Name, request.Enabled);
        var (ok, error) = await _workerService.SetAccountEnabledAsync(account.Name, request.Enabled);
        var dto = _dashboardStateService.BuildAccountDto(account);
        await _uiHub.Clients.All.AccountUpdated(dto);

        if (!ok)
        {
            return BadRequest(new { error, account = dto });
        }

        return Ok(dto);
    }

    [HttpGet("dropConfig")]
    public ActionResult<DropConfigResponse> GetDropConfig()
    {
        var mainConfig = _mainConfigService.MainConfig;
        if (mainConfig == null)
        {
            return NotFound("MainConfig is not loaded.");
        }

        var names = _descriptionService.SteamDescriptions?.Apps
            .ToDictionary(kv => kv.Key, kv => kv.Value.Name ?? string.Empty)
            ?? new Dictionary<uint, string>();

        return Ok(new DropConfigResponse(mainConfig.DropConfig, mainConfig.CheckItemDropCooldown, names));
    }

    [HttpPut("dropConfig")]
    public async Task<ActionResult<DropConfigResponse>> UpdateDropConfig([FromBody] UpdateDropConfigRequest request)
    {
        if (request?.DropConfig == null)
        {
            return BadRequest("DropConfig must not be null.");
        }

        var normalized = new List<DropConfig>(request.DropConfig.Count);
        foreach (var entry in request.DropConfig)
        {
            if (entry.GameId == 0)
            {
                return BadRequest("GameId must be greater than 0.");
            }

            var itemIds = entry.DropItemIds?.Where(id => id > 0).Distinct().ToList() ?? [];
            if (itemIds.Count == 0)
            {
                return BadRequest($"GameId {entry.GameId} must have at least one valid DropItemId.");
            }

            if (entry.CheckItemDropCooldown is <= 0)
            {
                return BadRequest($"GameId {entry.GameId} CheckItemDropCooldown must be empty or greater than 0.");
            }

            normalized.Add(new DropConfig
            {
                GameId = entry.GameId,
                DropItemIds = itemIds,
                CheckItemDropCooldown = entry.CheckItemDropCooldown
            });
        }

        await _mainConfigService.UpdateDropConfigAsync(normalized);
        await _descriptionService.RefreshMissingDescriptionsAsync();
        await _workerHub.Clients.All.UpdateDropConfig(normalized);

        var names = _descriptionService.SteamDescriptions?.Apps
            .ToDictionary(kv => kv.Key, kv => kv.Value.Name ?? string.Empty)
            ?? new Dictionary<uint, string>();

        return Ok(new DropConfigResponse(
            _mainConfigService.MainConfig!.DropConfig,
            _mainConfigService.MainConfig.CheckItemDropCooldown,
            names));
    }
}
