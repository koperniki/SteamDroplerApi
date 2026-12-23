using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Worker.Logic.SteamKitExtensions;
using SteamKit2;

namespace SteamDroplerApi.Worker.Logic
{
    public class SteamMachine
    {
        public LicenseHandler LicenseHandler { get; private set; }
        private readonly AccountTracker _accountTracker;
        private readonly SteamLoginHandler _loginHandler;
        private readonly SteamClient _client;
        private readonly MainConfig _mainConfig;
        private readonly Action? _onCompleted;
        private readonly CancellationTokenSource _callbackCts = new();
        private readonly CancellationTokenSource _sessionCts = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);

        private Task? _task;
        private readonly SteamWebHandler _steamWebHandler;
        private readonly PlayHandler _playHandler;
        private readonly DropHandler _dropHandler;

        public SteamMachine(AccountTracker accountTracker, int serverRecordMod, MainConfig mainConfig, Action? onCompleted = null)
        {
            _mainConfig = mainConfig;
            _onCompleted = onCompleted;

            DebugLog.Enabled = true;
            DebugLog.ClearListeners();
            DebugLog.AddListener((category, msg) =>
            {
                if (msg.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Time out", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
                    msg.Contains("Assertion", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Logger.Warning("[SteamKit/{Category}] {Message}", category, msg);
                }
            });

            var configuration = SteamConfiguration.Create(builder => builder
                .WithProtocolTypes(ProtocolTypes.WebSocket)
                .WithConnectionTimeout(TimeSpan.FromSeconds(10))
                .WithMachineInfoProvider(new AccountMachineInfoProvider(accountTracker.Account.Name))
                .WithServerListProvider(new RotatingServerListProvider(serverRecordMod)));

            _client = new SteamClient(configuration);
            var manager = new CallbackManager(_client);

            _accountTracker = accountTracker;
            _loginHandler = new SteamLoginHandler(accountTracker, _client, manager, () => _sessionCts.Cancel());
            _steamWebHandler = new SteamWebHandler(_client, _loginHandler);
            LicenseHandler = new LicenseHandler(_client, _steamWebHandler, accountTracker, _sendGate);

            var skipGames = new HashSet<uint>();
            _playHandler = new PlayHandler(accountTracker, _client, mainConfig, skipGames, _sendGate);
            _dropHandler = new DropHandler(accountTracker, _client, mainConfig, skipGames, _sendGate);

            _ = RunCallbacksAsync(manager, _callbackCts.Token);
        }

        private static async Task RunCallbacksAsync(CallbackManager manager, CancellationToken token)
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
                Log.Logger.Error(ex, "Unhandled error in SteamKit callback loop");
            }
        }

        public void Start(CancellationToken token)
        {
            _task = EasyIdling(token);
        }

        public void UpdateDropConfig(List<DropConfig> dropConfig)
        {
            _mainConfig.DropConfig = dropConfig;
        }

        public async Task StopAsync()
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
            if (_task != null)
            {
                await _task.ConfigureAwait(false);
            }

            await LogOf().ConfigureAwait(false);
        }

        private async Task EasyIdling(CancellationToken externalToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _sessionCts.Token);
            var token = linkedCts.Token;

            try
            {
                Log.Logger.Information("Try to login");
                var res = await _loginHandler.Login(token);

                if (res == EResult.OK)
                {
                    await LicenseHandler.InitCheck();

                    await _dropHandler.DetectingDroppableGames(token);

                    if (_mainConfig.DropOnceAndStop)
                    {
                        await _dropHandler.DropOnceAsync(token);
                        Log.Logger.Information("DropOnceAndStop completed for '{name}', stopping bot", _accountTracker.Account.Name);
                        await _accountTracker.Completed();
                        await LogOf();
                        _onCompleted?.Invoke();
                        return;
                    }

                    var playTask = _playHandler.PlayTask(token);
                    var dropTask = _dropHandler.DropTask(token);

                    await Task.WhenAll(playTask, dropTask);

                    if (_client.IsConnected)
                    {
                        _playHandler.StopGame();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Log.Logger.Information("EasyIdling stopped by cancellation");
            }
            catch (TaskCanceledException e)
            {
                Log.Logger.Error(e, "Error while EasyIdling as timeout");
                Log.Logger.Information("Exit without waiting");
            }
            catch (Exception e)
            {
                Log.Logger.Error(e, "Error while EasyIdling");
                await _accountTracker.ExitWithError(
                    $"{e.Message} {e.StackTrace} {e.InnerException?.Message} {e.InnerException?.StackTrace}");
            }
        }

        private async Task LogOf()
        {
            if (_client.IsConnected)
            {
                _client.Disconnect();
            }

            await _callbackCts.CancelAsync().ConfigureAwait(false);
        }
    }
}
