using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal static class LocalizationWorker
{
    internal const string Switch = "--localization-worker";
    internal sealed record Request(string Game, string Reports, bool VerifyOnly = false,
        bool AfterUpdater = false, bool BeforeGame = false, LocalizationJob.PreparedBuild Prepared = null,
        bool PrepareOnly = false, bool Restore = false);
    internal sealed record Result(LocalizationJob.Outcome Outcome = null, LocalizationJob.PreparedBuild Prepared = null,
        LocalizationJob.RestoreResult? Restored = null, string Error = null, bool ImagePreparationFailed = false);
    private sealed record Message(string Progress = null, Result Result = null);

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
                    value => Send(new Message(Progress: value)));
                Send(new Message(Result: new Result(Restored: restored)));
                return;
            }
            var prepared = request.Prepared;
            var outcome = LocalizationJob.Run(request.Game, request.Reports,
                value => Send(new Message(Progress: value)), verifyOnly: request.VerifyOnly,
                afterUpdater: request.AfterUpdater, beforeGame: request.BeforeGame, preparedBuild: prepared,
                onBuildVerified: value => prepared = value, prepareOnly: request.PrepareOnly, sessionMode: true);
            Send(new Message(Result: new Result(outcome, prepared)));
        }
        catch (Exception error)
        {
            DebugDiagnostics.Log($"WORKER failed: {error}");
            Send(new Message(Result: new Result(Error: error.Message,
                ImagePreparationFailed: error is LocalizationJob.ImagePreparationException)));
        }
    }

    internal static async Task<Result> RunAsync(Request request, Action<string> progress = null)
    {
        // The timed launch path only verifies and renames staged files. Avoid starting
        // another desktop process here. Preparation, verification and restore stay isolated.
        if ((request.BeforeGame || request.AfterUpdater) && !request.Restore && !request.PrepareOnly && !request.VerifyOnly)
        {
            var applied = await Task.Run(() => LocalizationJob.Run(request.Game, request.Reports,
                progress ?? (_ => { }), afterUpdater: request.AfterUpdater, beforeGame: request.BeforeGame,
                preparedBuild: request.Prepared, sessionMode: true)).ConfigureAwait(false);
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
        if (process.ExitCode != 0 || result == null)
            throw new IOException("汉化工作进程未正常完成。" + diagnostics.Trim());
        if (result.ImagePreparationFailed) throw new LocalizationJob.ImagePreparationException(result.Error, null);
        if (result.Error != null) throw new IOException(result.Error);
        return result;
    }
}
