using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using SteamDroplerApi.Core.Configs;

namespace SteamDroplerApi.Core.Models;

public class AccountDomainWorkerProxy(Account account, MainConfig mainConfig)
{
    public string ProxyId { get; } = Guid.NewGuid().ToString();
    public string? ConnectionId { get; private set; }
    public bool IsCompleted { get; private set; }
    private WorkerAssemblyLoadContext? Context { get; set; }
    public Account Account => account;

    private TaskCompletionSource<bool>? _waitConnectionTask;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _workerTask;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private static readonly string WorkerAssemblyPath = ResolveWorkerAssemblyPath();

    private static string ResolveWorkerAssemblyPath()
    {
        var configuredDir = Environment.GetEnvironmentVariable("STEAMDROPLER_WORKER_PATH");
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            var candidate = configuredDir.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? configuredDir
                : Path.Combine(configuredDir, "SteamDroplerApi.Worker.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        var localCandidate = Path.Combine(baseDir, "SteamDroplerApi.Worker.dll");
        if (File.Exists(localCandidate))
        {
            return localCandidate;
        }

        var currentRid = GetCurrentRid();
        var currentConfig = DetectBuildConfiguration(baseDir);

        // Fallback for local IDE / dotnet run execution where Worker is built in a sibling project directory.
        var dir = new DirectoryInfo(baseDir);
        while (dir != null)
        {
            var workerProjectBin = Path.Combine(dir.FullName, "SteamDroplerApi.Worker", "bin");
            if (Directory.Exists(workerProjectBin))
            {
                // 1. Prefer the exact mirrored subpath under bin/ (e.g. Release/net10.0/win-x64).
                var binMarker = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
                var binIdx = baseDir.IndexOf(binMarker, StringComparison.OrdinalIgnoreCase);
                if (binIdx >= 0)
                {
                    var relativeFromBin = baseDir[(binIdx + binMarker.Length)..];
                    var mirrored = Path.Combine(workerProjectBin, relativeFromBin, "SteamDroplerApi.Worker.dll");
                    if (File.Exists(mirrored))
                    {
                        return mirrored;
                    }
                }

                // 2. Otherwise search only candidates compatible with the current OS/architecture.
                var candidates = Directory.GetFiles(workerProjectBin, "SteamDroplerApi.Worker.dll", SearchOption.AllDirectories)
                    .Where(path => IsCompatibleWorkerPath(path, currentRid))
                    .OrderByDescending(path => PathMatchesSegment(path, currentRid))
                    .ThenByDescending(path => currentConfig != null && PathMatchesSegment(path, currentConfig))
                    .ThenByDescending(File.GetLastWriteTimeUtc)
                    .ToList();

                if (candidates.Count > 0)
                {
                    return candidates[0];
                }
            }

            dir = dir.Parent;
        }

        return localCandidate;
    }

    private static string GetCurrentRid()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : string.Empty;

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };

        return string.IsNullOrEmpty(os) ? arch : $"{os}-{arch}";
    }

    private static string? DetectBuildConfiguration(string path)
    {
        if (PathMatchesSegment(path, "Release")) return "Release";
        if (PathMatchesSegment(path, "Debug")) return "Debug";
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static bool IsCompatibleWorkerPath(string dllPath, string currentRid)
    {
        var parentName = Path.GetFileName(Path.GetDirectoryName(dllPath)) ?? string.Empty;

        // Exact match for current RID (e.g. win-x64).
        if (parentName.Equals(currentRid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // RID-agnostic build output (e.g. bin/Debug/net10.0/SteamDroplerApi.Worker.dll).
        if (parentName.StartsWith("net", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Exclude foreign RIDs such as win-arm64, linux-x64, linux-arm64.
        return false;
    }

    private static bool PathMatchesSegment(string path, string segment)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => p.Equals(segment, StringComparison.OrdinalIgnoreCase));
    }

    public Task Do(CancellationToken token)
    {
        if (Context == null && CanBeRun())
        {
            return RunAndWaitConnection(token);
        }

        return Task.CompletedTask;
    }

    private async Task RunAndWaitConnection(CancellationToken token)
    {
        StartProcess();
        _waitConnectionTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var isConnected = false;
        try
        {
            isConnected = await _waitConnectionTask.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        catch (TimeoutException)
        {
            isConnected = false;
        }

        if (isConnected)
        {
            await Task.Delay(TimeSpan.FromSeconds(mainConfig.StartTimeOut), token);
            return;
        }

        if (Context == null) return;
        await Kill();
    }

    private void StartProcess()
    {
        _cancellationTokenSource = new CancellationTokenSource();
        Context = new WorkerAssemblyLoadContext(ProxyId, WorkerAssemblyPath);

        var assembly = Context.LoadFromAssemblyPath(WorkerAssemblyPath);
        var type = assembly.GetType("SteamDroplerApi.Worker.Client")!;
        var methodInfo = type.GetMethod("Run", BindingFlags.Static | BindingFlags.Public)!;
        _workerTask = (Task)methodInfo.Invoke(null, new object[] { ProxyId, _cancellationTokenSource })!;
    }

    public void WorkerConnected(string connectionId)
    {
        ConnectionId = connectionId;
        _waitConnectionTask?.TrySetResult(true);
    }

    private bool CanBeRun()
    {
        if (IsCompleted || !account.Config.IdleEnable)
        {
            return false;
        }

        var hasNoError = account.RunConfig.LastLoginErrorTime == null ||
                         account.RunConfig.LastLoginErrorTime +
                         TimeSpan.FromSeconds(mainConfig.CoolDownAfterLoginError) <
                         DateTime.UtcNow;
        return hasNoError;
    }

    public void MarkCompleted()
    {
        IsCompleted = true;
        account.IsPlaying = false;
        ConnectionId = null;
    }

    public async Task DisableAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IsCompleted = false;
            account.IsPlaying = false;
            account.CurrentError = null;
            account.Status = BotStatus.Disabled;
            ConnectionId = null;
            await KillCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ResetForRestartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            IsCompleted = false;
            account.IsPlaying = false;
            account.CurrentError = null;
            account.Status = account.Config.IdleEnable ? BotStatus.Starting : BotStatus.Disabled;
            ConnectionId = null;
            await KillCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task Kill()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await KillCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task Reload(string? expectedConnectionId = null)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (expectedConnectionId != null &&
                ConnectionId != null &&
                !string.Equals(ConnectionId, expectedConnectionId, StringComparison.Ordinal))
            {
                return;
            }

            account.IsPlaying = false;
            ConnectionId = null;
            await KillCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task KillCoreAsync()
    {
        var workerTask = _workerTask;
        _workerTask = null;
        if (workerTask != null)
        {
            if (_cancellationTokenSource != null)
            {
                await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await workerTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
            finally
            {
                Context?.Unload();
                Context = null;
            }
        }
    }

    private sealed class WorkerAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _workerDirectory;

        public WorkerAssemblyLoadContext(string name, string workerAssemblyPath)
            : base(name: name, isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(workerAssemblyPath);
            _workerDirectory = Path.GetDirectoryName(workerAssemblyPath) ?? AppContext.BaseDirectory;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (assemblyPath != null)
            {
                return LoadFromAssemblyPath(assemblyPath);
            }

            if (!string.IsNullOrEmpty(assemblyName.Name))
            {
                var fallbackPath = Path.Combine(_workerDirectory, $"{assemblyName.Name}.dll");
                if (File.Exists(fallbackPath))
                {
                    return LoadFromAssemblyPath(fallbackPath);
                }
            }

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return libraryPath != null ? LoadUnmanagedDllFromPath(libraryPath) : IntPtr.Zero;
        }
    }
}
