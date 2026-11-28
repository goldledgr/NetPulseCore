using System.Runtime.InteropServices;
using NetPulse.Worker.Changes;
using NetPulse.Worker.Hosting;
using NetPulse.Worker.Storage;
using Serilog;

namespace NetPulse.Worker;

internal static partial class Program
{
    private const uint LoadLibrarySearchApplicationDir = 0x00000200;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

#if DEBUG
    private static readonly bool IsDevBuild = true;
#else
    private static readonly bool IsDevBuild = false;
#endif

    private static async Task<int> Main(string[] args)
    {
        // Native DLLs load only from System32 and the (admin-protected) install folder: no planting.
        SetDefaultDllDirectories(LoadLibrarySearchSystem32 | LoadLibrarySearchApplicationDir);

        if (!WorkerOptions.TryParse(args, out var options, out string argError))
            return ExitCodes.BadArguments;

        string dataDirectory;
        try
        {
            dataDirectory = SecureDirectory.Ensure(SecureDirectory.WorkerDataDirectory).FullName;
            SecureDirectory.Ensure(Path.Combine(dataDirectory, "logs"));
        }
        catch (Exception)
        {
            return ExitCodes.DataDirectoryUnsafe;
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(dataDirectory, "logs", "worker-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true)
            .CreateLogger();

        try
        {
            if (!IsDevBuild && !IsInstalledLocation())
            {
                Log.Error("Release builds must run from Program Files; refusing to start from {Path}", AppContext.BaseDirectory);
                return ExitCodes.WrongLocation;
            }
            if (IsDevBuild) Log.Warning("DEV BUILD: client executable path isn't verified");

            using var mutex = new Mutex(initiallyOwned: true, @"Global\NetPulseCore.Worker", out bool createdNew);
            if (!createdNew)
            {
                Log.Warning("Another worker is already running");
                return ExitCodes.AlreadyRunning;
            }

            var time = TimeProvider.System;
            using var store = JournalStore.Open(Path.Combine(dataDirectory, "journal.db"), time);
            var engine = new ChangeEngine(store, NetPulse.Platform.Settings.PlatformAccessors.CreateRegistry(), time, Log.Logger);
            engine.JournalChanged += () => WriteStatus(dataDirectory, store, time);

            bool rebooted = BootTracker.CheckAndRecord(store, time);
            var recovered = await engine.RunRecoveryAsync(rebooted, CancellationToken.None);
            if (recovered.Count > 0) Log.Information("Recovery handled {Count} change(s)", recovered.Count);
            WriteStatus(dataDirectory, store, time);

            // The worker ships in a "worker" subfolder next to NetPulse.exe.
            string? expectedClient = IsDevBuild ? null : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "NetPulse.exe"));
            var validator = new ProcessClientValidator(options!.ClientProcessId, expectedClient);
            var dispatcher = new RequestDispatcher(engine, store, IsDevBuild, Log.Logger);
            var server = new PipeServer(options.PipeName, options.ClientSid, validator, dispatcher, IdleTimeout, Log.Logger);

            Log.Information("Worker {Pid} listening for client {ClientPid}", Environment.ProcessId, options.ClientProcessId);
            await server.RunAsync(CancellationToken.None);
            return ExitCodes.Ok;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Worker failed");
            return ExitCodes.Failed;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static void WriteStatus(string directory, JournalStore store, TimeProvider time)
    {
        try
        {
            WorkerStatus.Write(directory, store, time);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Couldn't write status file");
        }
    }

    private static bool IsInstalledLocation()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        return baseDir.StartsWith(Path.Combine(programFiles, "NetPulseCore") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);

    private static class ExitCodes
    {
        public const int Ok = 0;
        public const int Failed = 1;
        public const int BadArguments = 2;
        public const int AlreadyRunning = 3;
        public const int DataDirectoryUnsafe = 4;
        public const int WrongLocation = 5;
    }
}
