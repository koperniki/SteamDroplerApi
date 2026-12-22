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

        private volatile bool _work = true;
        private Task? _task;
        private readonly SteamWebHandler _steamWebHandler;
        private readonly PlayHandler _playHandler;
        private readonly DropHandler _dropHandler;

        public SteamMachine(AccountTracker accountTracker, int serverRecordMod, MainConfig mainConfig)
        {
            var configuration = SteamConfiguration.Create(builder => builder
                .WithProtocolTypes(ProtocolTypes.Tcp | ProtocolTypes.WebSocket)
                .WithMachineInfoProvider(new AccountMachineInfoProvider(accountTracker.Account.Name))
                .WithServerListProvider(new RotatingServerListProvider(serverRecordMod)));

            _client = new SteamClient(configuration);
            var manager = new CallbackManager(_client);

            _accountTracker = accountTracker;
            _loginHandler = new SteamLoginHandler(accountTracker, _client, manager);
            _steamWebHandler = new SteamWebHandler(_client, _loginHandler);
            LicenseHandler = new LicenseHandler(_client, _steamWebHandler, accountTracker);

            var skipGames = new HashSet<uint>();
            _playHandler = new PlayHandler(accountTracker, _client, mainConfig, skipGames);
            _dropHandler = new DropHandler(accountTracker, _client, mainConfig, skipGames);

            Task.Run(() =>
            {
                while (_work)
                {
                    manager.RunWaitCallbacks(TimeSpan.FromSeconds(0.2));
                }
            });
        }

        public void Start(CancellationToken token)
        {
            _task = EasyIdling(token);
        }

        public async Task StopAsync()
        {
            if (_task != null)
            {
                await _task;
            }

            await LogOf();
        }

        private async Task EasyIdling(CancellationToken token)
        {
            try
            {
                Log.Logger.Information("Try to login");
                var res = await _loginHandler.Login(token);

                if (res == EResult.OK)
                {
                    await LicenseHandler.InitCheck();

                    await _dropHandler.DetectingDroppableGames(token);

                    var playTask = _playHandler.PlayTask(token);
                    var dropTask = _dropHandler.DropTask(token);

                    await playTask;
                    await dropTask;

                    _playHandler.StopGame();
                }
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

        private Task LogOf()
        {
            _work = false;
            _client.Disconnect();
            return Task.CompletedTask;
        }
    }
}
