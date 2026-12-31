using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal static class LocalizationWorker
{
    internal const string Switch = "--localization-worker";
    internal sealed record Request(string Game, string Reports, bool VerifyOnly = false,
        bool AfterUpdater = false, bool BeforeGame = false, LocalizationJob.PreparedBuild Prepared = null,
        bool PrepareOnly = false, bool Restore = false, bool Rearm = true, Guid? CancellationId = null);
    internal sealed record Result(LocalizationJob.Outcome Outcome = null, LocalizationJob.PreparedBuild Prepared = null,
        LocalizationJob.RestoreResult? Restored = null, string Error = null, bool ImagePreparationFailed = false,
        bool InvalidData = false, bool MemoryUnavailable = false);
    private sealed record Message(string Progress = null, Result Result = null);

    // Windows can refuse to start a process before it can send a result.
    // Treat this the same as a managed allocation failure, even across IPC.
    private sealed class MemoryUnavailableException() : IOException("系统暂时无法分配内存。");

    internal static bool IsMemoryStatus(int status) => unchecked((uint)status) is
        0xC0000017 or 0xC000009A or 0xC000012D or 0x80070008 or 0x8007000E or 0x800705AA or 0x800705AF;

    internal static bool IsMemoryPressure(Exception error) => error switch
    {
        OutOfMemoryException or MemoryUnavailableException => true,
        System.ComponentModel.Win32Exception { NativeErrorCode: 8 or 14 or 1450 or 1455 } => true,
        AggregateException batch => batch.InnerExceptions.Count > 0 && batch.InnerExceptions.All(IsMemoryPressure),
        _ => IsMemoryStatus(error.HResult) || error.InnerException is { } cause && IsMemoryPressure(cause)
    };

    internal static void Serve()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        void Send(Message message) => output.WriteLine(JsonSerializer.Serialize(message));
        try
        {
            var request = JsonSerializer.Deserialize<Request>(input.ReadLine() ?? "") ??
                throw new IOException("缺少汉化工作参数。");
            DebugDiagnostics.Start(LocalizationJob.AppData);
            if (request.Restore)
            {
                var restored = LocalizationJob.RestoreSession(request.Game, request.Reports,
                    value => Send(new Message(Progress: value)), rearm: request.Rearm);
                Send(new Message(Result: new Result(Restored: restored)));
                return;
            }
            // Only preparation is cancellable. Never terminate a worker in a write
            // or recovery transaction. The image worker keeps its checkpoints.
            using var cancel = new CancellationTokenSource();
            using var signal = request.PrepareOnly && request.CancellationId is Guid id
                ? EventWaitHandle.OpenExisting(CancelSignal(id)) : null;
            var wait = signal == null ? null : ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
            {
                try { cancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }, null, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                var prepared = request.Prepared;
                var outcome = LocalizationJob.Run(request.Game, request.Reports,
                    value => Send(new Message(Progress: value)), verifyOnly: request.VerifyOnly,
                    afterUpdater: request.AfterUpdater, beforeGame: request.BeforeGame, preparedBuild: prepared,
                    onBuildVerified: value => prepared = value, prepareOnly: request.PrepareOnly, sessionMode: true,
                    cancellation: cancel.Token);
                Send(new Message(Result: new Result(outcome, prepared)));
            }
            finally { wait?.Unregister(null); }
        }
        catch (Exception error)
        {
            DebugDiagnostics.Log($"WORKER failed: {error}");
            Send(new Message(Result: new Result(Error: error.Message,
                ImagePreparationFailed: error is LocalizationJob.ImagePreparationException,
                InvalidData: error is InvalidDataException, MemoryUnavailable: IsMemoryPressure(error))));
        }
    }

    private static string CancelSignal(Guid id) => $@"Local\DNFM-Prepare-{id:N}";

    internal static async Task<Result> RunAsync(Request request, Action<string> progress = null,
        CancellationToken cancellation = default, string launchSnapshot = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (request.PrepareOnly || request.Restore) GameSession.ClearExpectedMoves();
        // The timed launch path only verifies and renames staged files. Avoid starting
        // another desktop process here. Preparation, verification and restore stay isolated.
        if ((request.BeforeGame || request.AfterUpdater) && !request.Restore && !request.PrepareOnly && !request.VerifyOnly)
        {
            var applied = await Task.Run(() => LocalizationJob.Run(request.Game, request.Reports,
                progress ?? (_ => { }), afterUpdater: request.AfterUpdater, beforeGame: request.BeforeGame,
                preparedBuild: request.Prepared, sessionMode: true, launchSnapshot: launchSnapshot)).ConfigureAwait(false);
            return new Result(applied, request.Prepared);
        }
        string executable = Application.ExecutablePath;
        var start = new ProcessStartInfo
        {
            FileName = Path.GetExtension(executable).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                ? Environment.ProcessPath : executable,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (Path.GetExtension(executable).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(executable);
        start.ArgumentList.Add(Switch);
        if (request.PrepareOnly && cancellation.CanBeCanceled)
            request = request with { CancellationId = Guid.NewGuid() };
        using var signal = request.CancellationId is Guid id
            ? new EventWaitHandle(false, EventResetMode.ManualReset, CancelSignal(id)) : null;
        using var registration = signal == null ? default : cancellation.Register(() => signal.Set());
        using var process = Process.Start(start) ?? throw new IOException("无法启动汉化工作进程。");
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request)).ConfigureAwait(false);
        process.StandardInput.Close();
        Result result = null;
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            var message = JsonSerializer.Deserialize<Message>(line);
            if (message?.Progress is { } update) progress?.Invoke(update);
            if (message?.Result is { } completed) result = completed;
        }
        await process.WaitForExitAsync().ConfigureAwait(false);
        string diagnostics = await errors.ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (IsMemoryStatus(process.ExitCode) || result?.MemoryUnavailable == true)
            throw new MemoryUnavailableException();
        if (process.ExitCode != 0 || result == null)
            throw new IOException("汉化工作进程未正常完成。" + diagnostics.Trim());
        if (result.ImagePreparationFailed) throw new LocalizationJob.ImagePreparationException(result.Error, null);
        if (result.InvalidData) throw new InvalidDataException(result.Error);
        if (result.Error != null) throw new IOException(result.Error);
        return result;
    }
}
