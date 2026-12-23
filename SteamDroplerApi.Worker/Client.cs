using Microsoft.AspNetCore.SignalR.Client;
using Serilog;
using SteamDroplerApi.Core.Configs;
using SteamDroplerApi.Core.Models;
using SteamDroplerApi.Worker.Logic;

namespace SteamDroplerApi.Worker;

public static class Client
{
    public static async Task Run(string workerId, CancellationTokenSource cts)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost:7832/worker", options => options.Headers.Add("workerId", workerId))
            .Build();

        await connection.StartAsync();

        SteamMachine? machine = null;
        SignalRWorkerLogSink? logSink = null;

        connection.On<int, Account, MainConfig>("Start", (serverRecordMod, account, mainConfig) =>
        {
            if (machine != null)
            {
                Log.Logger.Warning("Try to start already started machine");
                return;
            }

            logSink = new SignalRWorkerLogSink(connection);
            var builder = new LoggerConfiguration()
                .WriteTo.Sink(logSink);
            if (mainConfig.LogWorker)
            {
                builder.WriteTo.File($"./logs/{account.Name}.log.txt", rollingInterval: RollingInterval.Day);
            }

            Log.Logger = builder.CreateLogger();
            Log.Logger.Information("Start machine");
            var tracker = new AccountTracker(account, connection);

            machine = new SteamMachine(tracker, serverRecordMod, mainConfig, () => cts.Cancel());
            machine.Start(cts.Token);
        });
        
        connection.On<List<uint>>("AddApps", async (ids) =>
        {
            Log.Logger.Information("Try to add apps {ids}", ids);
            if (machine != null)
            {
                await machine.LicenseHandler.AddFreeLicenseApp(ids);
            }
        });

        connection.On<uint>("AddPackage", async (id) =>
        {
            Log.Logger.Information("Try to add package {id}", id);
            if (machine != null)
            {
                await machine.LicenseHandler.AddFreeLicensePackage(id);
            }
        });

        connection.On<List<DropConfig>>("UpdateDropConfig", (dropConfig) =>
        {
            Log.Logger.Information("Received updated DropConfig ({count} entries)", dropConfig.Count);
            machine?.UpdateDropConfig(dropConfig);
        });

        connection.On("Stop", async () =>
        {
            Log.Logger.Information("Received Stop command from host");
            await cts.CancelAsync();
        });

        connection.Closed += async (_) =>
        {
            Log.Logger.Warning("Connection closed");
            await cts.CancelAsync();
        };

        try
        {
            await Task.Delay(TimeSpan.FromDays(2), cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        if (machine != null)
        {
            Log.Logger.Information("Try to stop steam machine");
            await machine.StopAsync();
        }

        Log.Logger.Information("Try to stop signalr connection");
        logSink?.Dispose();
        await connection.StopAsync();
    }
}