namespace SteamDroplerApi.Core.Configs;

public class MainConfig
{

    public int StartTimeOut { get; set; } = 30;
    public int CoolDownAfterLoginError { get; set; } = 120;
    public List<DropConfig> DropConfig { get; set; } = new();
    public bool LogWorker { get; set; } = false;
    public int IdDropCooldown { get; set; } = 0;
    public int IdDropErrorCooldown { get; set; } = 0;
    public int CheckItemDropCooldown { get; set; } = 30;
    public bool DropOnceAndStop { get; set; } = false;
    public bool SetOnlineOnIdle { get; set; } = false;
    public RunOrder? RunOrder { get; set; } = null;
    public bool ConsoleDashboard { get; set; } = false;
    public bool EnableInventorySync { get; set; } = false;
    public int InventorySyncCooldownMinutes { get; set; } = 5;
    public string ItemLanguage { get; set; } = "english";
    public string? SteamWebApiKey { get; set; }
    public string? MapFileFolderAbsolutePath { get; set; }
}