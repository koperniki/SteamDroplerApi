namespace SteamDroplerApi.Core.Models;

public sealed record DropRecordDto(
    string Timestamp,
    string Game,
    string ItemDef,
    string RawLine,
    uint? AppId = null,
    string? ItemName = null,
    string? Rarity = null,
    string? RarityTier = null,
    string? RarityColor = null,
    string? IconUrl = null);

public sealed record AccountDashboardDto(
    string Name,
    string? SteamId,
    string Status,
    bool IdleEnable,
    DropRecordDto? LastDrop,
    int DropCount,
    string? Error,
    List<uint> OwnedApps,
    List<uint> NotOwnedApps);

public sealed record DashboardSummaryDto(
    int TotalBots,
    int IdleBots,
    int ActiveBots,
    int ErrorBots,
    int CompletedBots,
    int DisabledBots,
    int TotalDrops,
    List<AccountDashboardDto> Accounts);
