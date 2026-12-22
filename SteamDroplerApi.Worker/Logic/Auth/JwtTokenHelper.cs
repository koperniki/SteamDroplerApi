using System.Buffers.Text;
using System.Text.Json;

namespace SteamDroplerApi.Worker.Logic.Auth;

public static class JwtTokenHelper
{
    public static DateTimeOffset? GetExpirationUtc(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        try
        {
            var payloadBytes = Base64Url.DecodeFromChars(parts[1]);
            using var doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.TryGetProperty("exp", out var expProp) && expProp.TryGetInt64(out var expUnix))
            {
                return DateTimeOffset.FromUnixTimeSeconds(expUnix);
            }
        }
        catch
        {
            // Malformed token treated as unknown/expired.
        }

        return null;
    }

    public static bool IsExpiredOrExpiringSoon(string? token, TimeSpan skew)
    {
        var expiration = GetExpirationUtc(token);
        if (expiration == null)
        {
            return true;
        }

        return expiration.Value <= DateTimeOffset.UtcNow.Add(skew);
    }
}
