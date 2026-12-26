using System.Net;
using System.Net.Http;
using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Worker.Logic.SteamKitExtensions;
using SteamKit2;

namespace SteamDroplerApi.Worker.Logic
{
    public sealed class SteamMachine : IAsyncDisposable
    {
        public LicenseHandler LicenseHandler { get; private set; }
        private readonly AccountTracker _accountTracker;
        private readonly SteamLoginHandler _loginHandler;
        private readonly SteamClient _client;
        private readonly MainConfig _mainConfig;
        private readonly ILogger _logger;
        private readonly Action? _onCompleted;
        private readonly CancellationTokenSource _callbackCts = new();
        private readonly CancellationTokenSource _sessionCts = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);

        private readonly Task _callbackTask;
        private Task? _task;
        private readonly SteamWebHandler _steamWebHandler;
        private readonly PlayHandler _playHandler;
        private readonly DropHandler _dropHandler;
        private int _stopped;
        private int _disposed;

        public SteamMachine(
            AccountTracker accountTracker,
            int serverRecordMod,
            MainConfig mainConfig,
            ILogger logger,
            IWebProxy? proxy = null,
            Action? onCompleted = null)
        {
            _mainConfig = mainConfig;
            _logger = logger;
            _onCompleted = onCompleted;

            var configuration = SteamConfiguration.Create(builder => builder
                .WithProtocolTypes(ProtocolTypes.WebSocket)
                .WithConnectionTimeout(TimeSpan.FromSeconds(10))
                .WithHttpClientFactory(purpose => CreateAccountHttpClient(purpose, proxy))
                .WithMachineInfoProvider(new AccountMachineInfoProvider(accountTracker.Account.Name))
                .WithServerListProvider(new RotatingServerListProvider(serverRecordMod)));

            _client = new SteamClient(configuration);
            var manager = new CallbackManager(_client);

            _accountTracker = accountTracker;
            _loginHandler = new SteamLoginHandler(accountTracker, _client, manager, _logger, () => _sessionCts.Cancel());
            _steamWebHandler = new SteamWebHandler(_client, _loginHandler, _logger, proxy);
            LicenseHandler = new LicenseHandler(_client, _steamWebHandler, accountTracker, _sendGate, _logger);

            var skipGames = new HashSet<uint>();
            _playHandler = new PlayHandler(accountTracker, _client, mainConfig, skipGames, _sendGate, _logger);
            _dropHandler = new DropHandler(accountTracker, _client, mainConfig, skipGames, _sendGate, _logger);

            _callbackTask = RunCallbacksAsync(manager, _callbackCts.Token);
        }

        private static HttpClient CreateAccountHttpClient(HttpClientPurpose purpose, IWebProxy? proxy)
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                UseCookies = false
            };

            if (proxy != null)
            {
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }

            return new HttpClient(handler, disposeHandler: true);
        }

        private async Task RunCallbacksAsync(CallbackManager manager, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await manager.RunWaitCallbackAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Unhandled error in SteamKit callback loop");
            }
        }

        public Task Start(CancellationToken token)
        {
            _task = EasyIdling(token);
            return _task;
        }

        public void UpdateDropConfig(List<DropConfig> dropConfig)
        {
            _mainConfig.DropConfig = dropConfig;
        }

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            try
            {
                await _sessionCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            if (_task != null)
            {
                try
                {
                    await _task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (TimeoutException)
                {
                }
            }

            await LogOf().ConfigureAwait(false);
        }

        private async Task EasyIdling(CancellationToken externalToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _sessionCts.Token);
            var token = linkedCts.Token;

            try
            {
                _logger.Information("Try to login");
                var res = await _loginHandler.Login(token).ConfigureAwait(false);

                if (res == EResult.OK)
                {
                    await LicenseHandler.InitCheck().ConfigureAwait(false);

                    await _dropHandler.DetectingDroppableGames(token).ConfigureAwait(false);

                    if (_mainConfig.DropOnceAndStop)
                    {
                        await _dropHandler.DropOnceAsync(token).ConfigureAwait(false);
                        _logger.Information("DropOnceAndStop completed for '{name}', stopping bot", _accountTracker.Account.Name);
                        await _accountTracker.Completed().ConfigureAwait(false);
                        await LogOf().ConfigureAwait(false);
                        _onCompleted?.Invoke();
                        return;
                    }

                    using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var playTask = _playHandler.PlayTask(runCts.Token);
                    var dropTask = _dropHandler.DropTask(runCts.Token);

                    var firstFinished = await Task.WhenAny(playTask, dropTask).ConfigureAwait(false);
                    await runCts.CancelAsync().ConfigureAwait(false);

                    // Propagate any fault from the task that terminated unexpectedly instead of idling forever.
                    await firstFinished.ConfigureAwait(false);
                    try
                    {
                        await Task.WhenAll(playTask, dropTask).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                    }

                    if (_client.IsConnected)
                    {
                        _playHandler.StopGame();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.Information("EasyIdling stopped by cancellation");
            }
            catch (TaskCanceledException e)
            {
                _logger.Error(e, "Error while EasyIdling as timeout");
                _logger.Information("Exit without waiting");
            }
            catch (Exception e)
            {
                _logger.Error(e, "Error while EasyIdling");
                await _accountTracker.ExitWithError(
                    $"{e.Message} {e.StackTrace} {e.InnerException?.Message} {e.InnerException?.StackTrace}").ConfigureAwait(false);
            }
        }

        private async Task LogOf()
        {
            try
            {
                _client.Disconnect();
            }
            catch
            {
            }

            try
            {
                await _callbackCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await _callbackTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await StopAsync().ConfigureAwait(false);
            _loginHandler.Dispose();
            _sessionCts.Dispose();
            _callbackCts.Dispose();
            _sendGate.Dispose();
        }
    }
}
