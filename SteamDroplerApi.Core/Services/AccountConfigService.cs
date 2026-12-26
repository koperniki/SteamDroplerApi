using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public class AccountConfigService
{
    private static readonly string AccountConfigPath = Path.Combine(ConfigsPathResolver.GetConfigsRoot(), "Accounts");
    private static readonly string AccountRunConfigPath = Path.Combine(AccountConfigPath, "Run");
    private readonly ILogger<AccountConfigService> _logger;
    private readonly AppSystemService _systemService;

    private readonly object _accountsLock = new();
    private readonly List<Account> _accounts;
    public IReadOnlyList<Account> Accounts
    {
        get
        {
            lock (_accountsLock)
            {
                return _accounts.ToList();
            }
        }
    }

    public AccountConfigService(ILogger<AccountConfigService> logger, AppSystemService systemService)
    {
        _logger = logger;
        _systemService = systemService;
        _accounts = new List<Account>();
    }


    public async Task ReadAccounts()
    {
        var directory = new DirectoryInfo(AccountConfigPath);
        if (!directory.Exists)
        {
            _logger.LogError("Accounts config folder doesnt exist at '{path}'. Exit app", AccountConfigPath);
            await _systemService.StopApplication();
            return;
        }

        var runDirectory = new DirectoryInfo(AccountRunConfigPath);
        if (!runDirectory.Exists)
        {
            runDirectory.Create();
        }

        var files = directory.GetFiles("*.json");


        foreach (var fileInfo in files)
        {
            try
            {
                var account = await ReadAccount(fileInfo);
                lock (_accountsLock)
                {
                    _accounts.Add(account);
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error with reading account config: {config}", fileInfo.Name);
            }
        }
    }

    private async Task<Account> ReadAccount(FileInfo fileInfo)
    {
        var name = Path.GetFileNameWithoutExtension(fileInfo.Name);
        var data = await File.ReadAllTextAsync(fileInfo.FullName);
        var account = JsonConvert.DeserializeObject<AccountConfig>(data)!;

        var runConfigFile = new FileInfo(Path.Combine(AccountRunConfigPath, fileInfo.Name));
        var runConfig = new AccountRunConfig();
        if (runConfigFile.Exists)
        {
            var runData = await File.ReadAllTextAsync(runConfigFile.FullName);
            runConfig = JsonConvert.DeserializeObject<AccountRunConfig>(runData) ?? new AccountRunConfig();
        }

        return new Account(name, account, runConfig);
    }

    public async Task SaveRunAccountConfig(Account account)
    {
        var runDirectory = new DirectoryInfo(AccountRunConfigPath);
        var file = Path.Combine(runDirectory.FullName, $"{account.Name}.json");
        await File.WriteAllTextAsync(file, JsonConvert.SerializeObject(account.RunConfig, Formatting.Indented));
    }

    public Account? FindAccount(string accountName)
    {
        lock (_accountsLock)
        {
            return _accounts.FirstOrDefault(a => a.Name.Equals(accountName, StringComparison.OrdinalIgnoreCase));
        }
    }

    public async Task<(bool Ok, Account? Account, string? Error)> CreateAccountAsync(string name, AccountConfig config)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return (false, null, "Account name is required.");
        }

        if (trimmedName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            trimmedName = trimmedName[..^5].Trim();
        }

        if (string.IsNullOrWhiteSpace(trimmedName)
            || trimmedName.Contains("..")
            || trimmedName.Contains('/')
            || trimmedName.Contains('\\')
            || trimmedName.StartsWith('.')
            || trimmedName.EndsWith('.')
            || trimmedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return (false, null, "Account name contains invalid filename characters.");
        }

        Directory.CreateDirectory(AccountConfigPath);
        Directory.CreateDirectory(AccountRunConfigPath);

        var file = Path.Combine(AccountConfigPath, $"{trimmedName}.json");
        lock (_accountsLock)
        {
            if (_accounts.Any(a => a.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)) || File.Exists(file))
            {
                return (false, null, $"Account '{trimmedName}' already exists.");
            }
        }

        var json = JsonConvert.SerializeObject(config, AccountConfigSerializerSettings);
        await File.WriteAllTextAsync(file, json);

        var account = new Account(trimmedName, config, new AccountRunConfig());
        lock (_accountsLock)
        {
            if (_accounts.Any(a => a.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
            {
                return (false, null, $"Account '{trimmedName}' already exists.");
            }
            _accounts.Add(account);
        }

        _logger.LogInformation("Created new account config: {account} (AuthType: {authType}, IdleEnable: {idleEnable})",
            account.Name, config.AuthType, config.IdleEnable);
        return (true, account, null);
    }

    public async Task<bool> AddAppsToAccount(string accountName, List<uint> apps)
    {
        var account = FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        account.RunConfig.AppsToAdd = account.RunConfig.AppsToAdd.Union(apps).ToList();
        await SaveRunAccountConfig(account);
        return true;
    }

    public async Task<bool> AddPackageToAccount(string accountName, uint packageId)
    {
        var account = FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        account.RunConfig.PackagesToAdd = account.RunConfig.PackagesToAdd.Union(new[] { packageId }).ToList();
        await SaveRunAccountConfig(account);
        return true;
    }

    private static readonly JsonSerializerSettings AccountConfigSerializerSettings = new()
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() }
    };

    public async Task<bool> SetIdleEnableAsync(string accountName, bool enabled)
    {
        var account = FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        account.Config.IdleEnable = enabled;
        var file = Path.Combine(AccountConfigPath, $"{account.Name}.json");
        var json = JsonConvert.SerializeObject(account.Config, AccountConfigSerializerSettings);
        await File.WriteAllTextAsync(file, json);
        return true;
    }

    public bool ResetAccountRunConfig(string accountName)
    {
        var account = FindAccount(accountName);
        if (account == null)
        {
            return false;
        }

        var runFile = Path.Combine(AccountRunConfigPath, $"{account.Name}.json");
        if (File.Exists(runFile))
        {
            File.Delete(runFile);
        }

        account.RunConfig = new AccountRunConfig();
        account.CurrentError = null;
        account.IsPlaying = false;
        return true;
    }

    public async Task AddApps(List<uint> apps)
    {
        foreach (var account in Accounts)
        {
            account.RunConfig.AppsToAdd = account.RunConfig.AppsToAdd.Union(apps).ToList();
            await SaveRunAccountConfig(account);
        }
    }

    public async Task AddPackage(uint packageId)
    {
        foreach (var account in Accounts)
        {
            account.RunConfig.PackagesToAdd = account.RunConfig.PackagesToAdd.Union(new[] { packageId }).ToList();
            await SaveRunAccountConfig(account);
        }
    }
}