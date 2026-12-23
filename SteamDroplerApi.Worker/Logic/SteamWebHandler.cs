using System.Net;
using System.Security.Cryptography;
using RestSharp;
using Serilog;
using SteamKit2;

namespace SteamDroplerApi.Worker.Logic;

public class SteamWebHandler
{
    private static readonly Uri SteamCheckoutUrl = new("https://checkout.steampowered.com");
    private static readonly Uri SteamCommunityUrl = new("https://steamcommunity.com");
    private static readonly Uri SteamHelpUrl = new("https://help.steampowered.com");
    private static readonly Uri SteamStoreUrl = new("https://store.steampowered.com");

    private static readonly Uri[] CookieDomains =
    [
        SteamCheckoutUrl,
        SteamCommunityUrl,
        SteamHelpUrl,
        SteamStoreUrl
    ];

    private readonly SteamClient _steamClient;
    private readonly SteamLoginHandler _loginHandler;
    private readonly ILogger _logger;
    private readonly IWebProxy? _proxy;
    private CookieContainer _cookieContainer = new();
    private string _sessionId = string.Empty;
    private bool _initialized;

    public SteamWebHandler(SteamClient steamClient, SteamLoginHandler loginHandler, ILogger logger, IWebProxy? proxy = null)
    {
        _steamClient = steamClient;
        _loginHandler = loginHandler;
        _logger = logger;
        _proxy = proxy;
    }

    public async Task<bool> TryAddFreeLicensePackage(uint packageId)
    {
        await RefreshSessionIfExpiredAsync().ConfigureAwait(false);

        using var client = CreateRestClient();
        var request = new RestRequest(new Uri(SteamStoreUrl, $"/freelicense/addfreelicense/{packageId}"));
        if (!string.IsNullOrEmpty(_sessionId))
        {
            request.AddParameter("sessionid", _sessionId);
        }

        var response = await client.ExecutePostAsync(request).ConfigureAwait(false);
        return response.IsSuccessful;
    }

    private async Task RefreshSessionIfExpiredAsync()
    {
        if (!_initialized)
        {
            await InitAsync(forceRefresh: false).ConfigureAwait(false);
            return;
        }

        using var client = CreateRestClient();
        var request = new RestRequest(new Uri(SteamStoreUrl, "/account"));
        var response = await client.ExecuteAsync(request).ConfigureAwait(false);
        var responsePath = response.ResponseUri;
        if (responsePath == null ||
            responsePath.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase) ||
            responsePath.Host.Equals("lostauth", StringComparison.OrdinalIgnoreCase))
        {
            await InitAsync(forceRefresh: true).ConfigureAwait(false);
        }
    }

    private async Task InitAsync(bool forceRefresh)
    {
        if (_steamClient.SteamID == null)
        {
            throw new InvalidOperationException("Cannot initialize Steam web session before SteamClient is logged in.");
        }

        var accessToken = await _loginHandler.EnsureValidAccessTokenAsync(forceRefresh).ConfigureAwait(false);
        if (string.IsNullOrEmpty(accessToken))
        {
            _logger.Warning("AccessToken is unavailable; Steam web session could not be initialized");
            return;
        }

        _sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var steamLoginSecure = Uri.EscapeDataString($"{(ulong)_steamClient.SteamID}||{accessToken}");
        var timeZoneOffset = $"{(int)DateTimeOffset.Now.Offset.TotalSeconds}{Uri.EscapeDataString(",")}0";

        var container = new CookieContainer();
        foreach (var domain in CookieDomains)
        {
            var host = $".{domain.Host}";
            container.Add(new Cookie("sessionid", _sessionId, "/", host));
            container.Add(new Cookie("steamLoginSecure", steamLoginSecure, "/", host) { Secure = true });
            container.Add(new Cookie("timezoneOffset", timeZoneOffset, "/", host));
        }

        _cookieContainer = container;
        _initialized = true;
    }

    private RestClient CreateRestClient() => new(new RestClientOptions
    {
        CookieContainer = _cookieContainer,
        Proxy = _proxy
    });
}
