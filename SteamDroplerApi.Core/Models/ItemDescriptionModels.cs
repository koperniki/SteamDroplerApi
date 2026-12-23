namespace SteamDroplerApi.Core.Models;

public sealed class ItemDescriptionsCache
{
    public Dictionary<uint, Dictionary<string, SteamItemDescription>> Apps { get; set; } = new();
}

public sealed class SteamItemDescription
{
    public uint AppId { get; set; }
    public string ItemDefId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? MarketHashName { get; set; }
    public string? Type { get; set; }
    public string? Rarity { get; set; }
    public string RarityTier { get; set; } = "unknown";
    public string? Color { get; set; }
    public string? BackgroundColor { get; set; }
    public string? IconUrl { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
