using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamDroplerApi.Worker.Logic;

public class PlayHandler
{
    private readonly AccountTracker _accountTracker;
    private readonly SteamClient _client;
    private readonly MainConfig _mainConfig;
    private readonly HashSet<uint> _skipGames;
    private readonly SemaphoreSlim _sendGate;
    private readonly ILogger _logger;

    public PlayHandler(AccountTracker accountTracker, SteamClient client, MainConfig mainConfig,
        HashSet<uint> skipGames, SemaphoreSlim sendGate, ILogger logger)
    {
        _accountTracker = accountTracker;
        _client = client;
        _mainConfig = mainConfig;
        _skipGames = skipGames;
        _sendGate = sendGate;
        _logger = logger;
    }
    
    public async Task PlayTask(CancellationToken token)
    {
        var queueList = new Queue<uint>(_mainConfig.DropConfig.Select(t => t.GameId).Distinct());
        _logger.Information("Possible games [{games}]", queueList);
        if (_mainConfig.SetOnlineOnIdle)
        {
            await SetPersonaStateAsync(EPersonaState.Online, token).ConfigureAwait(false);
        }
        await _accountTracker.Plays();
        while (!token.IsCancellationRequested)
        {
            SyncQueueWithConfig(queueList);
            if (queueList.Count > 0)
            {
                await PlayGamesAsync(queueList.ToList(), token);
                var lastItem = queueList.Dequeue();
                queueList.Enqueue(lastItem);
            }

            await Task.Delay(1000 * 60 * 2, token);
        }
    }

    private void SyncQueueWithConfig(Queue<uint> queue)
    {
        var configured = _mainConfig.DropConfig.Select(t => t.GameId).Distinct().ToHashSet();
        var current = queue.ToList();
        queue.Clear();

        foreach (var id in current)
        {
            if (configured.Remove(id))
            {
                queue.Enqueue(id);
            }
        }

        foreach (var added in configured)
        {
            queue.Enqueue(added);
        }
    }
    
    private async Task PlayGamesAsync(List<uint> gamesIds, CancellationToken token)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        var games = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        foreach (var gameId in gamesIds)
        {
            if (_skipGames.Contains(gameId))
            {
                continue;
            }

            games.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed
            {
                game_id = new GameID(gameId),
            });
        }

        await _sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client.IsConnected)
            {
                _client.Send(games);
                _logger.Information("Sent CMsgClientGamesPlayed");
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }
    
    private async Task SetPersonaStateAsync(EPersonaState state, CancellationToken token)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        var steamFriends = _client.GetHandler<SteamFriends>();
        if (steamFriends == null)
        {
            return;
        }

        await _sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_client.IsConnected)
            {
                steamFriends.SetPersonaState(state);
                _logger.Information("Set Steam persona state to {state}", state);
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public void StopGame()
    {
        var games = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        games.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed()
        {
            game_id = 0
        });
        _client.Send(games);
    }
}