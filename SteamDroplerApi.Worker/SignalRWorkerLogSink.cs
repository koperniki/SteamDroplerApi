using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Serilog.Core;
using Serilog.Events;

namespace SteamDroplerApi.Worker;

public sealed class SignalRWorkerLogSink : ILogEventSink, IDisposable
{
    private readonly HubConnection _connection;
    private readonly Channel<string> _channel;
    private readonly CancellationTokenSource _cts = new();

    public SignalRWorkerLogSink(HubConnection connection)
    {
        _connection = connection;
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(250)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _ = Task.Run(PumpAsync);
    }

    public void Emit(LogEvent logEvent)
    {
        var level = logEvent.Level switch
        {
            LogEventLevel.Verbose => "VRB",
            LogEventLevel.Debug => "DBG",
            LogEventLevel.Information => "INF",
            LogEventLevel.Warning => "WRN",
            LogEventLevel.Error => "ERR",
            LogEventLevel.Fatal => "FTL",
            _ => "INF"
        };

        var message = logEvent.RenderMessage();
        var line = $"[{logEvent.Timestamp:HH:mm:ss} {level}] {message}";
        if (logEvent.Exception != null)
        {
            line = $"{line} | {logEvent.Exception.GetType().Name}: {logEvent.Exception.Message}";
        }

        _channel.Writer.TryWrite(line);
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var line in _channel.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (_connection.State != HubConnectionState.Connected)
                {
                    continue;
                }

                try
                {
                    await _connection.SendAsync("WorkerLog", line, _cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore transient send errors while worker is shutting down.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        _cts.Dispose();
    }
}
