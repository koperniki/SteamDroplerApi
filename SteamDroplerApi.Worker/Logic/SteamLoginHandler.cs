using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Worker.Logic.Auth;
using SteamDroplerApi.Worker.Logic.SteamKitExtensions;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

namespace SteamDroplerApi.Worker.Logic
{
    public sealed class SteamLoginHandler : IDisposable
    {
        private const int MaxConnectRetries = 5;

        private readonly AccountTracker _accountTracker;
        private readonly SteamClient _client;
        private readonly SteamUser _sUser;
        private readonly Account _steamAccount;
        private readonly ILogger _logger;
        private readonly TaskCompletionSource<EResult> _loginTcs;
        private readonly SemaphoreSlim _tokenRefreshLock = new(1, 1);
        private readonly Action? _onSessionDisconnected;
        private readonly List<IDisposable> _subscriptions = new(4);

        private CancellationToken _cancellationToken;
        private CancellationTokenRegistration _cancelRegistration;
        private string? _refreshToken;
        private string? _accessToken;
        private string? _guardData;
        private int _retryCount;
        private bool _usedStoredToken;
        private bool _fullAuthAttempted;
        private bool _isLoggedIn;
        private bool _reconnectingForRetry;
        private EResult? _lastLoggedOffResult;
        private int _disposed;

        public SteamLoginHandler(AccountTracker accountTracker, SteamClient client, CallbackManager manager, ILogger logger, Action? onSessionDisconnected = null)
        {
            _steamAccount = accountTracker.Account;
            _accountTracker = accountTracker;
            _client = client;
            _logger = logger;
            _onSessionDisconnected = onSessionDisconnected;
            _sUser = _client.GetRequiredHandler<SteamUser>();

            _loginTcs = new TaskCompletionSource<EResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            _subscriptions.Add(manager.Subscribe<SteamClient.ConnectedCallback>(OnConnected));
            _subscriptions.Add(manager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected));
            _subscriptions.Add(manager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn));
            _subscriptions.Add(manager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff));
        }

        public Task<EResult> Login(CancellationToken cancellationToken = default)
        {
            _cancellationToken = cancellationToken;
            _cancelRegistration.Dispose();
            _cancelRegistration = cancellationToken.Register(() => _loginTcs.TrySetCanceled(cancellationToken));
            _ = _accountTracker.ReportStatus(BotStatus.Connecting);
            _client.Connect();
            return _loginTcs.Task;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _cancelRegistration.Dispose();
            foreach (var sub in _subscriptions)
            {
                sub.Dispose();
            }
            _subscriptions.Clear();
            _tokenRefreshLock.Dispose();
        }

        public async Task<string?> EnsureValidAccessTokenAsync(bool forceRefresh = false)
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) &&
                !JwtTokenHelper.IsExpiredOrExpiringSoon(_accessToken, TimeSpan.FromMinutes(10)))
            {
                return _accessToken;
            }

            await _tokenRefreshLock.WaitAsync(_cancellationToken).ConfigureAwait(false);
            try
            {
                if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) &&
                    !JwtTokenHelper.IsExpiredOrExpiringSoon(_accessToken, TimeSpan.FromMinutes(10)))
                {
                    return _accessToken;
                }

                if (_client.SteamID == null || string.IsNullOrEmpty(_refreshToken))
                {
                    return _accessToken;
                }

                var tokenResult = await _client.Authentication
                    .GenerateAccessTokenForAppAsync(_client.SteamID, _refreshToken, allowRenewal: true)
                    .ConfigureAwait(false);

                _accessToken = tokenResult.AccessToken;
                string? renewedRefreshToken = null;
                if (!string.IsNullOrEmpty(tokenResult.RefreshToken))
                {
                    _refreshToken = tokenResult.RefreshToken;
                    renewedRefreshToken = tokenResult.RefreshToken;
                }

                await _accountTracker.UpdateTokens(_accessToken, renewedRefreshToken).ConfigureAwait(false);
                return _accessToken;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to refresh Steam access token for '{name}'", _steamAccount.Name);
                return _accessToken;
            }
            finally
            {
                _tokenRefreshLock.Release();
            }
        }

        private async Task OnConnected(SteamClient.ConnectedCallback callback)
        {
            _logger.Information("Connected to Steam ({endpoint})! Logging in '{name}'...",
                _client.CurrentEndPoint, _steamAccount.Name);
            await _accountTracker.ReportStatus(BotStatus.LoggingIn).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(_steamAccount.RunConfig.Token) && !_fullAuthAttempted)
            {
                _usedStoredToken = true;
                _refreshToken = _steamAccount.RunConfig.Token;
                _accessToken = _steamAccount.RunConfig.AccessToken;
                _guardData = _steamAccount.RunConfig.GuardData;

                LogOnWithRefreshToken(_steamAccount.Name, _refreshToken);
                return;
            }

            await BeginFullAuthAsync().ConfigureAwait(false);
        }

        private async Task BeginFullAuthAsync()
        {
            _usedStoredToken = false;
            _fullAuthAttempted = true;

            IAuthenticator auth = _steamAccount.Config.AuthType switch
            {
                AuthType.Console => new UserConsoleAuthenticator(),
                AuthType.WithSecretKey or AuthType.MaFile => new TwoFactorAuth(_steamAccount.Config.SharedSecret ?? string.Empty),
                AuthType.Device => new DeviceAuth(),
                _ => new DeviceAuth()
            };

            try
            {
                var machineName = AccountMachineInfoProvider.GetMachineName(_steamAccount.Name);
                var authSession = await _client.Authentication.BeginAuthSessionViaCredentialsAsync(
                    new AuthSessionDetails
                    {
                        Username = _steamAccount.Name,
                        Password = _steamAccount.Config.Password,
                        ClientOSType = EOSType.Windows10,
                        DeviceFriendlyName = machineName,
                        PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
                        IsPersistentSession = true,
                        WebsiteID = "Client",
                        GuardData = _steamAccount.RunConfig.GuardData,
                        Authenticator = auth,
                    }).ConfigureAwait(false);

                var pollResponse = await authSession.PollingWaitForResultAsync(_cancellationToken).ConfigureAwait(false);
                _refreshToken = pollResponse.RefreshToken;
                _accessToken = pollResponse.AccessToken;
                if (!string.IsNullOrEmpty(pollResponse.NewGuardData))
                {
                    _guardData = pollResponse.NewGuardData;
                }

                LogOnWithRefreshToken(pollResponse.AccountName, pollResponse.RefreshToken);
            }
            catch (OperationCanceledException)
            {
                _loginTcs.TrySetCanceled(_cancellationToken);
            }
            catch (AuthenticationException e)
            {
                await _accountTracker.LoginWithError($"{e.Result}: {e.Message}").ConfigureAwait(false);
                _logger.Error(e, "Authentication failed with {result}", e.Result);
                _loginTcs.TrySetResult(e.Result);
            }
            catch (Exception e)
            {
                await _accountTracker.LoginWithError(e.Message).ConfigureAwait(false);
                _logger.Error(e, "Error while logging in");
                _loginTcs.TrySetResult(EResult.UnexpectedError);
            }
        }

        private void LogOnWithRefreshToken(string username, string refreshToken)
        {
            _sUser.LogOn(new SteamUser.LogOnDetails
            {
                Username = username,
                AccessToken = refreshToken,
                ShouldRememberPassword = true,
                MachineName = AccountMachineInfoProvider.GetMachineName(_steamAccount.Name),
                LoginID = AccountMachineInfoProvider.GetLoginId(_steamAccount.Name),
                ClientOSType = EOSType.Windows10,
            });
        }

        private async Task OnDisconnected(SteamClient.DisconnectedCallback callback)
        {
            if (_reconnectingForRetry && !_cancellationToken.IsCancellationRequested)
            {
                _reconnectingForRetry = false;
                return;
            }

            if (!_isLoggedIn && !callback.UserInitiated && _retryCount < MaxConnectRetries && !_cancellationToken.IsCancellationRequested)
            {
                _retryCount++;
                _logger.Warning("Disconnected during login, retrying next CM server ({attempt}/{max})",
                    _retryCount, MaxConnectRetries);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), _cancellationToken).ConfigureAwait(false);
                    _client.Connect();
                    return;
                }
                catch (OperationCanceledException)
                {
                    _loginTcs.TrySetCanceled(_cancellationToken);
                    return;
                }
            }

            var reason = _lastLoggedOffResult.HasValue
                ? $"LoggedOff: {_lastLoggedOffResult.Value}"
                : "Connection lost";

            _logger.Information("Disconnected from Steam (userInitiated: {userInitiated}, reason: {reason})",
                callback.UserInitiated, reason);
            _loginTcs.TrySetResult(EResult.NoConnection);

            if (!callback.UserInitiated)
            {
                _onSessionDisconnected?.Invoke();
                await _accountTracker.Disconnected(reason).ConfigureAwait(false);
            }
        }

        private async Task OnLoggedOn(SteamUser.LoggedOnCallback callback)
        {
            _logger.Information("OnLoggedOn with result {result} / {extResult}", callback.Result, callback.ExtendedResult);

            if (callback.Result == EResult.OK)
            {
                _isLoggedIn = true;

                await EnsureValidAccessTokenAsync(forceRefresh: false).ConfigureAwait(false);
                await _accountTracker.LoggedIn(_client.SteamID!, _refreshToken!, _accessToken, _guardData).ConfigureAwait(false);

                _logger.Information("Successful login for '{name}' (SteamID: {steamId})", _steamAccount.Name, _client.SteamID);
                _loginTcs.TrySetResult(EResult.OK);
                return;
            }

            if (_usedStoredToken && callback.Result is EResult.Expired or EResult.AccessDenied or EResult.InvalidPassword or EResult.AccountLogonDenied)
            {
                _logger.Warning("Stored refresh token rejected ({result}), clearing token and falling back to full auth",
                    callback.Result);
                await _accountTracker.TokenExpired().ConfigureAwait(false);
                _refreshToken = null;
                _accessToken = null;

                if (_client.IsConnected)
                {
                    await BeginFullAuthAsync().ConfigureAwait(false);
                }
                else
                {
                    _reconnectingForRetry = true;
                    _client.Connect();
                }

                return;
            }

            if (callback.Result is EResult.TryAnotherCM or EResult.ServiceUnavailable or EResult.NoConnection &&
                _retryCount < MaxConnectRetries && !_cancellationToken.IsCancellationRequested)
            {
                _retryCount++;
                _logger.Warning("CM server rejected logon with {result}, switching to next server ({attempt}/{max})",
                    callback.Result, _retryCount, MaxConnectRetries);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), _cancellationToken).ConfigureAwait(false);
                    _reconnectingForRetry = true;
                    _client.Connect();
                    return;
                }
                catch (OperationCanceledException)
                {
                    _loginTcs.TrySetCanceled(_cancellationToken);
                    return;
                }
            }

            _logger.Warning("Unable to logon to Steam: {result} / {extResult}", callback.Result, callback.ExtendedResult);
            await _accountTracker.LoginWithError($"{callback.Result} / {callback.ExtendedResult}").ConfigureAwait(false);
            _loginTcs.TrySetResult(callback.Result);
        }

        private void OnLoggedOff(SteamUser.LoggedOffCallback callback)
        {
            _lastLoggedOffResult = callback.Result;
            _logger.Warning("Logged off of Steam: {result}", callback.Result);
        }
    }
}
