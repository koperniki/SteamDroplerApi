using System.Globalization;
using System.Text.RegularExpressions;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Core.Services;

public sealed record SteamEconTagInfo(
    string? Category,
    string? InternalName,
    string? LocalizedCategoryName,
    string? LocalizedTagName,
    string? Color);

public static partial class RarityClassifier
{
    private static readonly string[] RarityCategoryKeywords =
    [
        "rarity",
        "quality",
        "grade",
        "tier",
        "редкость",
        "качество"
    ];

    [GeneratedRegex(@"^[0-9a-fA-F]{6}$")]
    private static partial Regex SixHexRegex();

    public static (string? RarityLabel, string RarityTier, string? ColorHex) Classify(
        string? nameColor,
        string? itemType,
        IEnumerable<SteamEconTagInfo>? tags)
    {
        string? rarityLabel = null;
        string? tagColor = null;
        string? tagInternalName = null;

        if (tags != null)
        {
            foreach (var tag in tags)
            {
                if (IsRarityCategory(tag.Category) || IsRarityCategory(tag.LocalizedCategoryName))
                {
                    rarityLabel = !string.IsNullOrWhiteSpace(tag.LocalizedTagName)
                        ? tag.LocalizedTagName.Trim()
                        : tag.InternalName?.Trim();
                    tagInternalName = tag.InternalName?.Trim();
                    tagColor = NormalizeHexColor(tag.Color);
                    break;
                }
            }

            if (rarityLabel == null)
            {
                foreach (var tag in tags)
                {
                    var candidate = tag.LocalizedTagName ?? tag.InternalName;
                    if (!string.IsNullOrWhiteSpace(candidate) && MatchTierByKeywords(candidate) != null)
                    {
                        rarityLabel = candidate.Trim();
                        tagInternalName = tag.InternalName?.Trim();
                        tagColor = NormalizeHexColor(tag.Color);
                        break;
                    }
                }
            }
        }

        var normalizedNameColor = NormalizeHexColor(nameColor);
        var effectiveColor = tagColor ?? normalizedNameColor;

        var tier = MatchTierByKeywords(rarityLabel)
                   ?? MatchTierByKeywords(tagInternalName)
                   ?? MatchTierByKeywords(itemType)
                   ?? MatchTierByColor(effectiveColor)
                   ?? "unknown";

        if (string.IsNullOrWhiteSpace(rarityLabel) && tier != "unknown")
        {
            rarityLabel = TierToDisplayLabel(tier);
        }

        return (rarityLabel, tier, effectiveColor);
    }

    public static string? NormalizeHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim().TrimStart('#');
        if (!SixHexRegex().IsMatch(cleaned))
        {
            return null;
        }

        return $"#{cleaned.ToUpperInvariant()}";
    }

    private const string PrimaryIconCdnHost = "https://community.akamai.steamstatic.com/economy/image/";
    private const string LegacyFastlyPrefix = "https://community.fastly.steamstatic.com/economy/image/";

    public static string? BuildIconUrl(string? rawIconUrl)
    {
        if (string.IsNullOrWhiteSpace(rawIconUrl))
        {
            return null;
        }

        var trimmed = rawIconUrl.Trim();
        if (trimmed.StartsWith(LegacyFastlyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return $"{PrimaryIconCdnHost}{trimmed[LegacyFastlyPrefix.Length..].TrimStart('/')}";
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"{PrimaryIconCdnHost}{trimmed.TrimStart('/')}";
    }

    private static bool IsRarityCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        foreach (var keyword in RarityCategoryKeywords)
        {
            if (category.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? MatchTierByKeywords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lower = text.Trim().ToLowerInvariant();

        // Check most specific / highest tiers first so "uncommon" doesn't match "common",
        // and "ultra rare" / "exceedingly rare" doesn't match plain "rare".
        if (ContainsAny(lower, "immortal", "contraband", "exceedingly rare", "precious", "special", "gold", "бессмертн", "контрабанд", "драгоценн", "невероятно редк"))
        {
            return "immortal";
        }

        if (ContainsAny(lower, "ancient", "covert", "ultra rare", "ultra-rare", "ultrarare", "extraordinary", "secret", "arcana", "древн", "тайн", "экстраординарн"))
        {
            return "ancient";
        }

        if (ContainsAny(lower, "legendary", "classified", "master-crafted", "master crafted", "mastercrafted", "легендарн", "засекреченн"))
        {
            return "legendary";
        }

        if (ContainsAny(lower, "mythical", "mythic", "restricted", "epic", "exceptional", "purple", "мифическ", "эпическ", "запрещенн", "запрещённ"))
        {
            return "mythical";
        }

        if (ContainsAny(lower, "uncommon", "industrial", "необычн", "промышленн"))
        {
            return "uncommon";
        }

        if (ContainsAny(lower, "rare", "mil-spec", "milspec", "field-tested", "редк", "армейск"))
        {
            return "rare";
        }

        if (ContainsAny(lower, "common", "consumer", "base grade", "standard", "normal", "stock", "обычн", "ширпотреб", "базов"))
        {
            return "common";
        }

        return null;
    }

    private static string? MatchTierByColor(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#')
        {
            return null;
        }

        // Exact well-known Steam Economy palette matches first
        switch (hex.ToUpperInvariant())
        {
            case "#B0C3D9":
            case "#9DA1A9":
            case "#D2D2D2":
            case "#B2B2B2":
                return "common";
            case "#5E98D9":
            case "#476291":
            case "#1EB954":
            case "#38F3AB":
                return "uncommon";
            case "#4B69FF":
            case "#2B6CB0":
                return "rare";
            case "#8847FF":
            case "#9B59B6":
                return "mythical";
            case "#D32CE6":
            case "#E91E63":
                return "legendary";
            case "#EB4B4B":
            case "#CF6A32":
            case "#B23A3A":
                return "ancient";
            case "#E4AE39":
            case "#FFD700":
            case "#CAAB05":
            case "#ADE55C":
                return "immortal";
        }

        // Fallback hue-based classification for custom game hex colors
        if (!int.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !int.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !int.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return null;
        }

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 28)
        {
            return "common"; // gray / white / black
        }

        double hue;
        if (max == r)
        {
            hue = 60.0 * (((g - b) / (double)delta) % 6.0);
        }
        else if (max == g)
        {
            hue = 60.0 * (((b - r) / (double)delta) + 2.0);
        }
        else
        {
            hue = 60.0 * (((r - g) / (double)delta) + 4.0);
        }

        if (hue < 0)
        {
            hue += 360.0;
        }

        return hue switch
        {
            < 20 or >= 340 => "ancient",   // red
            < 58 => "immortal",            // gold / orange-yellow
            < 165 => "uncommon",           // green / teal
            < 250 => "rare",               // blue
            < 290 => "mythical",           // purple / violet
            _ => "legendary"               // magenta / pink
        };
    }

    private static string TierToDisplayLabel(string tier) => tier switch
    {
        "common" => "Common",
        "uncommon" => "Uncommon",
        "rare" => "Rare",
        "mythical" => "Mythical",
        "legendary" => "Legendary",
        "ancient" => "Ancient",
        "immortal" => "Immortal",
        _ => "Unknown"
    };

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
