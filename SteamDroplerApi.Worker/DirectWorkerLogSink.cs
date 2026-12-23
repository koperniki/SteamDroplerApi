using System.Threading.Channels;
using Serilog.Core;
using Serilog.Events;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Models;

namespace SteamDroplerApi.Worker;

public sealed class DirectWorkerLogSink : ILogEventSink, IAsyncDisposable, IDisposable
{
    private readonly Account _account;
    private readonly IBotHostCallbacks _callbacks;
    private readonly Channel<string> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private int _disposed;

    public DirectWorkerLogSink(Account account, IBotHostCallbacks callbacks)
    {
        _account = account;
        _callbacks = callbacks;
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(250)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _pumpTask = Task.Run(PumpAsync);
    }

    public void Emit(LogEvent logEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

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
                try
                {
                    await _callbacks.OnWorkerLogAsync(_account, line).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore transient log forwarding errors during shutdown.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _cts.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            _cts.Cancel();
            _pumpTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
