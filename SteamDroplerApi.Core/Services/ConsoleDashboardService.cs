using Microsoft.Extensions.Logging;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public sealed class ConsoleDashboardService
{
    private enum SortColumn
    {
        Name,
        Status,
        LastDrop,
        Error,
        SteamId
    }

    private static readonly Dictionary<string, int> StatusPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(BotStatus.Idle)] = 1,
        [nameof(BotStatus.TryDrop)] = 2,
        [nameof(BotStatus.CheckingGames)] = 3,
        [nameof(BotStatus.LoggingIn)] = 4,
        [nameof(BotStatus.Connecting)] = 5,
        [nameof(BotStatus.Starting)] = 6,
        [nameof(BotStatus.DropOnceAndStop)] = 7,
        [nameof(BotStatus.Disconnected)] = 8,
        [nameof(BotStatus.Error)] = 9,
        [nameof(BotStatus.Disabled)] = 10
    };

    private readonly ILogger<ConsoleDashboardService> _logger;
    private readonly MainConfigService _mainConfigService;
    private readonly AccountConfigService _accountConfigService;
    private readonly DashboardStateService _dashboardStateService;
    private readonly ConsoleLoggingControl _consoleLoggingControl;
    private readonly string _webUiDisplay;

    private readonly CancellationTokenSource _cts = new();
    private Task? _renderTask;
    private bool _active;

    private int _pageIndex;
    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortAscending = true;
    private int _lastWidth = -1;
    private int _lastHeight = -1;

    public ConsoleDashboardService(
        ILogger<ConsoleDashboardService> logger,
        MainConfigService mainConfigService,
        AccountConfigService accountConfigService,
        DashboardStateService dashboardStateService,
        ConsoleLoggingControl consoleLoggingControl)
    {
        _logger = logger;
        _mainConfigService = mainConfigService;
        _accountConfigService = accountConfigService;
        _dashboardStateService = dashboardStateService;
        _consoleLoggingControl = consoleLoggingControl;
        _webUiDisplay = NetworkAddressHelper.FormatWebUiUrls();
    }

    public Task StartAsync()
    {
        if (_mainConfigService.MainConfig?.ConsoleDashboard != true)
        {
            return Task.CompletedTask;
        }

        if (Console.IsOutputRedirected)
        {
            _logger.LogWarning("ConsoleDashboard is enabled, but stdout is redirected; keeping standard console logs.");
            return Task.CompletedTask;
        }

        _active = true;
        _consoleLoggingControl.SetEnabled(false);

        try
        {
            Console.CursorVisible = false;
            Console.Clear();
        }
        catch
        {
            // Ignore terminal capabilities limitations.
        }

        _renderTask = Task.Run(() => RunLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (!_active)
        {
            return;
        }

        await _cts.CancelAsync();
        if (_renderTask != null)
        {
            try
            {
                await _renderTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            Console.ResetColor();
            Console.Clear();
            Console.CursorVisible = true;
        }
        catch
        {
        }

        _consoleLoggingControl.SetEnabled(true);
        _active = false;
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        var nextRenderUtc = DateTime.MinValue;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var inputHandled = HandleKeyboardInput();
                var now = DateTime.UtcNow;

                if (inputHandled || now >= nextRenderUtc)
                {
                    RenderFrame();
                    nextRenderUtc = now.AddMilliseconds(500);
                }

                await Task.Delay(50, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _consoleLoggingControl.SetEnabled(true);
            _logger.LogWarning(ex, "ConsoleDashboard stopped due to terminal error");
        }
    }

    private bool HandleKeyboardInput()
    {
        if (Console.IsInputRedirected)
        {
            return false;
        }

        var changed = false;
        try
        {
            while (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                switch (key.Key)
                {
                    case ConsoleKey.PageUp:
                        _pageIndex = Math.Max(0, _pageIndex - 1);
                        changed = true;
                        break;
                    case ConsoleKey.PageDown:
                        _pageIndex++;
                        changed = true;
                        break;
                    case ConsoleKey.Home:
                        _pageIndex = 0;
                        changed = true;
                        break;
                    case ConsoleKey.End:
                        _pageIndex = int.MaxValue;
                        changed = true;
                        break;
                    case ConsoleKey.S:
                        _sortColumn = (SortColumn)(((int)_sortColumn + 1) % Enum.GetValues<SortColumn>().Length);
                        _pageIndex = 0;
                        changed = true;
                        break;
                    case ConsoleKey.R:
                        _sortAscending = !_sortAscending;
                        _pageIndex = 0;
                        changed = true;
                        break;
                }
            }
        }
        catch
        {
            // Ignore transient console input errors.
        }

        return changed;
    }

    private void RenderFrame()
    {
        int width;
        int height;
        try
        {
            width = Console.WindowWidth;
            height = Console.WindowHeight;
        }
        catch
        {
            width = 120;
            height = 30;
        }

        if (width < 20 || height < 7)
        {
            return;
        }

        if (width != _lastWidth || height != _lastHeight)
        {
            _lastWidth = width;
            _lastHeight = height;
            try
            {
                Console.Clear();
            }
            catch
            {
            }
        }

        var summary = _dashboardStateService.BuildSummary(_accountConfigService.Accounts);
        var sorted = SortAccounts(summary.Accounts);

        // Layout:
        // Row 0..1: Header (2 lines)
        // Row 2: Table column header
        // Row 3: Separator
        // Row 4..(height-3): Account rows
        // Row height-2: Bottom separator
        // Row height-1: Footer with controls
        var rowsCapacity = Math.Max(1, height - 6);
        var totalPages = Math.Max(1, (int)Math.Ceiling(sorted.Count / (double)rowsCapacity));
        _pageIndex = Math.Clamp(_pageIndex, 0, totalPages - 1);

        var startIdx = _pageIndex * rowsCapacity;
        var pageItems = sorted.Skip(startIdx).Take(rowsCapacity).ToList();
        var lineWidth = width - 1;

        var inProgress = summary.TotalBots - summary.IdleBots - summary.CompletedBots - summary.ErrorBots - summary.DisabledBots;

        Console.SetCursorPosition(0, 0);

        // Header line 1: summary stats
        WriteHeaderLine1(summary, inProgress, lineWidth);

        // Header line 2: page & sort info
        var fromNum = sorted.Count == 0 ? 0 : startIdx + 1;
        var toNum = startIdx + pageItems.Count;
        var sortDir = _sortAscending ? "ASC" : "DESC";
        var headerLine2 = $"Web UI: {_webUiDisplay} | Page {_pageIndex + 1}/{totalPages} ({fromNum}-{toNum} of {sorted.Count}) | Sort: {_sortColumn} {sortDir}";
        WritePaddedLine(headerLine2, lineWidth, ConsoleColor.DarkGray);

        // Column widths
        const int steamIdW = 18;
        const int nameW = 18;
        const int statusW = 15;
        var remaining = Math.Max(20, lineWidth - (steamIdW + nameW + statusW + 12)); // 4 separators " | "
        var dropW = Math.Max(12, (int)(remaining * 0.58));
        var errorW = Math.Max(8, remaining - dropW);

        // Row 2: Table header
        var colHeader = $"{Pad("SteamId", steamIdW)} | {Pad("BotName", nameW)} | {Pad("Status", statusW)} | {Pad("LastDrop", dropW)} | {Pad("Error", errorW)}";
        WritePaddedLine(colHeader, lineWidth, ConsoleColor.White);

        // Row 3: Separator
        var sep = $"{new string('-', steamIdW)}-+-{new string('-', nameW)}-+-{new string('-', statusW)}-+-{new string('-', dropW)}-+-{new string('-', errorW)}";
        WritePaddedLine(sep, lineWidth, ConsoleColor.DarkGray);

        // Account rows
        for (var i = 0; i < rowsCapacity; i++)
        {
            if (i < pageItems.Count)
            {
                WriteAccountRow(pageItems[i], steamIdW, nameW, statusW, dropW, errorW, lineWidth);
            }
            else
            {
                WritePaddedLine(string.Empty, lineWidth, null);
            }
        }

        // Bottom separator
        WritePaddedLine(new string('-', lineWidth), lineWidth, ConsoleColor.DarkGray);

        // Footer (last line — no trailing newline to avoid scrolling the terminal)
        var footer = " [PgUp/PgDn] Page | [Home/End] First/Last | [S] Sort column | [R] Reverse sort | [Ctrl+C] Exit";
        WriteFooterLine(footer, lineWidth);
    }

    private static void WriteHeaderLine1(DashboardSummaryDto summary, int inProgress, int lineWidth)
    {
        var written = 0;
        void WriteSeg(string text, ConsoleColor? color = null)
        {
            if (written >= lineWidth) return;
            var slice = text.Length + written > lineWidth ? text[..(lineWidth - written)] : text;
            if (color.HasValue) Console.ForegroundColor = color.Value;
            else Console.ResetColor();
            Console.Write(slice);
            written += slice.Length;
        }

        WriteSeg("SteamDropler  ", ConsoleColor.White);
        WriteSeg($"Bots: {summary.TotalBots}  ");
        WriteSeg($"Idle: {summary.IdleBots}  ", ConsoleColor.Green);
        if (inProgress > 0) WriteSeg($"Active: {inProgress}  ", ConsoleColor.Cyan);
        if (summary.CompletedBots > 0) WriteSeg($"Done: {summary.CompletedBots}  ", ConsoleColor.Blue);
        if (summary.ErrorBots > 0) WriteSeg($"Err: {summary.ErrorBots}  ", ConsoleColor.Yellow);
        if (summary.DisabledBots > 0) WriteSeg($"Off: {summary.DisabledBots}  ", ConsoleColor.DarkGray);
        WriteSeg($"| Drops: {summary.TotalDrops}", ConsoleColor.White);

        Console.ResetColor();
        if (written < lineWidth)
        {
            Console.Write(new string(' ', lineWidth - written));
        }
        Console.WriteLine();
    }

    private static void WriteAccountRow(
        AccountDashboardDto acc,
        int steamIdW,
        int nameW,
        int statusW,
        int dropW,
        int errorW,
        int lineWidth)
    {
        var steamId = Pad(acc.SteamId ?? "-", steamIdW);
        var name = Pad(acc.Name, nameW);
        var statusText = Pad(FormatStatusLabel(acc.Status), statusW);
        var dropText = Pad(FormatLastDrop(acc.LastDrop), dropW);
        var errorText = Pad(acc.Error ?? string.Empty, errorW);

        var written = 0;
        void WriteCell(string text, ConsoleColor? color = null)
        {
            if (written >= lineWidth) return;
            var slice = text.Length + written > lineWidth ? text[..(lineWidth - written)] : text;
            if (color.HasValue) Console.ForegroundColor = color.Value;
            else Console.ResetColor();
            Console.Write(slice);
            written += slice.Length;
        }

        WriteCell(steamId, ConsoleColor.Gray);
        WriteCell(" | ", ConsoleColor.DarkGray);
        WriteCell(name, ConsoleColor.White);
        WriteCell(" | ", ConsoleColor.DarkGray);
        WriteCell(statusText, GetStatusColor(acc.Status));
        WriteCell(" | ", ConsoleColor.DarkGray);
        WriteCell(dropText, acc.LastDrop != null ? GetRarityColor(acc.LastDrop.RarityTier) : ConsoleColor.DarkGray);
        WriteCell(" | ", ConsoleColor.DarkGray);
        WriteCell(errorText, !string.IsNullOrEmpty(acc.Error) ? ConsoleColor.Yellow : ConsoleColor.DarkGray);

        Console.ResetColor();
        if (written < lineWidth)
        {
            Console.Write(new string(' ', lineWidth - written));
        }
        Console.WriteLine();
    }

    private static void WritePaddedLine(string text, int lineWidth, ConsoleColor? color)
    {
        if (color.HasValue) Console.ForegroundColor = color.Value;
        else Console.ResetColor();

        var formatted = text.Length > lineWidth ? text[..lineWidth] : text.PadRight(lineWidth);
        Console.WriteLine(formatted);
        Console.ResetColor();
    }

    private static void WriteFooterLine(string text, int lineWidth)
    {
        Console.ForegroundColor = ConsoleColor.Black;
        Console.BackgroundColor = ConsoleColor.Gray;
        var formatted = text.Length > lineWidth ? text[..lineWidth] : text.PadRight(lineWidth);
        Console.Write(formatted);
        Console.ResetColor();
    }

    private List<AccountDashboardDto> SortAccounts(List<AccountDashboardDto> accounts)
    {
        var dir = _sortAscending ? 1 : -1;
        var copy = new List<AccountDashboardDto>(accounts);
        copy.Sort((a, b) => Compare(a, b) * dir);
        return copy;
    }

    private int Compare(AccountDashboardDto a, AccountDashboardDto b) => _sortColumn switch
    {
        SortColumn.SteamId => StringComparer.Ordinal.Compare(a.SteamId ?? string.Empty, b.SteamId ?? string.Empty),
        SortColumn.Name => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
        SortColumn.Status => CompareStatus(a.Status, b.Status),
        SortColumn.LastDrop => StringComparer.Ordinal.Compare(a.LastDrop?.Timestamp ?? string.Empty, b.LastDrop?.Timestamp ?? string.Empty),
        SortColumn.Error => StringComparer.OrdinalIgnoreCase.Compare(a.Error ?? string.Empty, b.Error ?? string.Empty),
        _ => 0
    };

    private static int CompareStatus(string a, string b)
    {
        var pa = StatusPriority.GetValueOrDefault(a, 99);
        var pb = StatusPriority.GetValueOrDefault(b, 99);
        return pa != pb ? pa.CompareTo(pb) : StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    private static string FormatStatusLabel(string status) => status switch
    {
        nameof(BotStatus.LoggingIn) => "Login",
        nameof(BotStatus.CheckingGames) => "CheckGames",
        _ => status
    };

    private static ConsoleColor GetStatusColor(string status) => status switch
    {
        nameof(BotStatus.Idle) => ConsoleColor.Green,
        nameof(BotStatus.Error) => ConsoleColor.Yellow,
        nameof(BotStatus.DropOnceAndStop) => ConsoleColor.Blue,
        nameof(BotStatus.Disabled) => ConsoleColor.DarkGray,
        nameof(BotStatus.Disconnected) => ConsoleColor.Gray,
        _ => ConsoleColor.Cyan
    };

    private static ConsoleColor GetRarityColor(string? tier) => tier?.ToLowerInvariant() switch
    {
        "common" => ConsoleColor.Gray,
        "uncommon" => ConsoleColor.DarkCyan,
        "rare" => ConsoleColor.Blue,
        "mythical" => ConsoleColor.DarkMagenta,
        "legendary" => ConsoleColor.Magenta,
        "ancient" => ConsoleColor.Red,
        "immortal" => ConsoleColor.Yellow,
        _ => ConsoleColor.Gray
    };

    private static string FormatLastDrop(DropRecordDto? drop)
    {
        if (drop == null)
        {
            return "-";
        }

        var itemLabel = !string.IsNullOrWhiteSpace(drop.ItemName) ? drop.ItemName : drop.ItemDef;
        if (!string.IsNullOrEmpty(drop.Timestamp) || !string.IsNullOrEmpty(drop.Game) || !string.IsNullOrEmpty(itemLabel))
        {
            return $"{drop.Timestamp} - {drop.Game} - {itemLabel}";
        }

        return drop.RawLine;
    }

    private static string Pad(string value, int width)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ');
        if (singleLine.Length > width)
        {
            return width > 1 ? string.Concat(singleLine.AsSpan(0, width - 1), "~") : singleLine[..width];
        }

        return singleLine.PadRight(width);
    }
}
