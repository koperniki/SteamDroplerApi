using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SteamDroplerApi;
using SteamDroplerApi.Core;
using SteamDroplerApi.Core.Services;
using SteamDroplerApi.Worker;

var contentRoot = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
    ? AppContext.BaseDirectory
    : Directory.GetCurrentDirectory();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot
});
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls("http://0.0.0.0:7832");
}

var consoleLevelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
var consoleLoggingControl = new ConsoleLoggingControl(enabled =>
    consoleLevelSwitch.MinimumLevel = enabled ? LogEventLevel.Information : (LogEventLevel)int.MaxValue);

var mainLogPath = Path.Combine(ConfigsPathResolver.GetLogsRoot(), "log.txt");
Log.Logger = new LoggerConfiguration().MinimumLevel.Override("Microsoft", LogEventLevel.Fatal)
    .WriteTo.Console(levelSwitch: consoleLevelSwitch)
    .WriteTo.File(mainLogPath, rollingInterval: RollingInterval.Day)
    .CreateLogger();

builder.Services.AddSerilog();
builder.Services.AddSignalR();
builder.Services.AddHostedService<StartupService>();
builder.Services.AddSingleton<MainConfigService>();
builder.Services.AddSingleton<AccountConfigService>();
builder.Services.AddSingleton<GoogleSheetsService>();
builder.Services.AddSingleton<AppSystemService>();
builder.Services.AddSingleton<IBotSessionFactory, SteamBotSessionFactory>();
builder.Services.AddSingleton<IBotHostCallbacks, BotHostBridge>();
builder.Services.AddSingleton<WorkerService>();
builder.Services.AddSingleton<DropService>();
builder.Services.AddSingleton<SteamDescriptionService>();
builder.Services.AddSingleton<ItemDescriptionService>();
builder.Services.AddSingleton<ItemInventorySyncService>();
builder.Services.AddSingleton<DashboardStateService>();
builder.Services.AddSingleton(consoleLoggingControl);
builder.Services.AddSingleton<ConsoleDashboardService>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddControllers();
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: "AllowAll",
        policy =>
        {
            policy.SetIsOriginAllowed(_ => true)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        });
});

var app = builder.Build();
app.UseCors("AllowAll");
app.UseSwagger();
app.UseSwaggerUI();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapHub<UiHub>("/ui-hub");
app.MapFallbackToFile("index.html");

var itemSyncService = app.Services.GetRequiredService<ItemInventorySyncService>();
var dashboardState = app.Services.GetRequiredService<DashboardStateService>();
var accountConfigs = app.Services.GetRequiredService<AccountConfigService>();
var uiHubContext = app.Services.GetRequiredService<IHubContext<UiHub, IUiHubClient>>();
itemSyncService.MappingsUpdated += async items =>
{
    dashboardState.RefreshCachedLastDrops(accountConfigs.Accounts.Select(a => a.Name));
    await uiHubContext.Clients.All.ItemMappingsUpdated(items.ToList());
};

try
{
    app.Run();
}
catch
{
    if (AppSystemService.NeedRestart)
    {
        Console.WriteLine("Wait restart 5s...");
        Thread.Sleep(5000);
        var currentProcess = Path.GetFullPath(Process.GetCurrentProcess().MainModule!.FileName);
        Process.Start(currentProcess);
    }
}
