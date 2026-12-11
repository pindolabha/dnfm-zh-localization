using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static partial class LocalizationJob
{
    private sealed record LaunchFile(string Name, string Original, string Patched, string Stamp, string OriginalStamp = null);
    private sealed record LaunchPlan(string Id, PreparedBuild Build, SessionRecord Session,
        LaunchFile[] Files, Summary Summary, string Report, string PreparedKey = null);

    private static string LaunchRoot(string game) => Path.Combine(game, "DNFM_Data", ".dnfm-prepared");

    private static string LaunchDestination(string game, string name) => name switch
    {
        WindowsLocalizationPack.GroupName or WindowsLocalizationPack.IndexName =>
            Path.Combine(game, "DNFM_Data", "StreamingAssets", "script", name),
        _ => UiPath(game, name)
    };

    private static LaunchPlan ReadLaunchPlan(string game)
    {
        string root = LaunchRoot(game);
        string path = Path.Combine(root, "plan.json");
        if (!File.Exists(path)) return null;
        RequireRegular(root, FileAttributes.Directory);
        var plan = JsonSerializer.Deserialize<LaunchPlan>(ReadRegularFile(path), Json);
        if (plan == null || !Guid.TryParseExact(plan.Id, "N", out _) || plan.Files == null || plan.Build == null ||
            plan.Session == null || !string.Equals(game, plan.Build.Root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预备资源清单无效，请重新开启汉化。");
        if (plan.Files.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Files.Length)
            throw new InvalidDataException("预备资源清单包含重复文件。");
        foreach (var file in plan.Files) _ = LaunchDestination(game, file.Name);
        return plan;
    }

    private static LaunchPlan TryReusePreparedLaunch(string game, string reports, string key, string[] buildStamps)
    {
        var plan = ReadLaunchPlan(game);
        if (plan == null || plan.PreparedKey != key || !buildStamps.SequenceEqual(plan.Build.Stamps)) return null;
        string session = SessionDirectory(game, reports);
        var reportRoot = Path.GetDirectoryName(Path.GetDirectoryName(plan.Report));
        if (!string.Equals(reportRoot, Path.GetFullPath(Path.GetDirectoryName(session)), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(plan.Report) || File.Exists(Path.Combine(session, "active.json"))) return null;
        string directory = Path.Combine(LaunchRoot(game), plan.Id);
        string next = Path.Combine(directory, "next");
        string source = Path.Combine(directory, "source");
        string backup = BackupDirectory(session, plan.Session);
        try
        {
            foreach (string path in new[] { directory, next, source, backup })
                RequireRegular(path, FileAttributes.Directory);
            return plan.Files.AsParallel().WithDegreeOfParallelism(6).All(file =>
                IsLaunchFileReady(file, LaunchDestination(game, file.Name), Path.Combine(next, file.Name)) &&
                File.Exists(Path.Combine(source, file.Name)) && File.Exists(Path.Combine(backup, file.Name))) ? plan : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException || error is AggregateException grouped &&
            grouped.Flatten().InnerExceptions.All(inner => inner is IOException or UnauthorizedAccessException))
        {
            return null;
        }
    }

    private static bool IsLaunchFileReady(LaunchFile file, string live, string ready)
    {
        RequireRegular(Path.GetDirectoryName(live), FileAttributes.Directory);
        return BuildStamp(ready) == file.Stamp &&
            (file.OriginalStamp != null && OriginalChangeStamp(live) == file.OriginalStamp || FileDigest(live) == file.Original);
    }

    private static bool IsPreparedBatchInstalled(string game, string reports)
    {
        var plan = ReadLaunchPlan(game);
        if (plan?.PreparedKey == null || !HasSession(game, reports)) return false;
        try
        {
            return plan.Files.AsParallel().WithDegreeOfParallelism(6).All(file =>
                FileDigest(LaunchDestination(game, file.Name)) == file.Patched);
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(inner =>
            inner is IOException or UnauthorizedAccessException))
        {
            return false;
        }
    }

    private static void PrepareLaunch(string game, PreparedBuild build, SessionRecord session,
        Payload[] payloads, Summary summary, string report, string preparedKey)
    {
        string root = LaunchRoot(game);
        RequireRegular(Path.GetDirectoryName(root), FileAttributes.Directory);
        Directory.CreateDirectory(root);
        RequireRegular(root, FileAttributes.Directory);
        var previous = ReadLaunchPlan(game);
        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(root, id);
        string source = Path.Combine(directory, "source");
        string next = Path.Combine(directory, "next");
        Directory.CreateDirectory(next);
        Directory.CreateDirectory(source);
        var files = new LaunchFile[payloads.Length];
        try
        {
            Parallel.For(0, payloads.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
            {
                var payload = payloads[i];
                string name = Path.GetFileName(payload.Path);
                string saved = Path.Combine(source, name);
                File.WriteAllBytes(saved, payload.Bytes);
                if (FileDigest(saved) != payload.After) throw new IOException("预备资源校验失败。");
                string ready = Path.Combine(next, name);
                File.Copy(saved, ready);
                if (FileDigest(ready) != payload.After) throw new IOException("启动暂存资源校验失败。");
                files[i] = new(name, payload.Before, payload.After, BuildStamp(ready),
                    VerifiedOriginalStamp(payload.Path, payload.Before));
            });
            WriteAtomic(Path.Combine(root, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(
                new LaunchPlan(id, build, session, files, summary, report, preparedKey), Json));
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
        if (previous != null)
        {
            try
            {
                string old = Path.Combine(root, previous.Id);
                if (Directory.Exists(old))
                {
                    RequireRegular(old, FileAttributes.Directory);
                    Directory.Delete(old, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Outcome ApplyPreparedLaunch(string game, string reports, bool beforeGame, Action<string> progress)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var plan = ReadLaunchPlan(game);
        if (plan == null) return null;
        string directory = Path.Combine(LaunchRoot(game), plan.Id);
        RequireRegular(directory, FileAttributes.Directory);
        string next = Path.Combine(directory, "next");
        RequireRegular(next, FileAttributes.Directory);
        string[] buildFiles = [Path.Combine(game, "DNFM.exe"), Path.Combine(game, "GameAssembly.dll"),
            Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata", "global-metadata.dat")];
        string[] buildStamps = buildFiles.Select(BuildStamp).ToArray();
        if (!buildStamps.SequenceEqual(plan.Build.Stamps) && !buildFiles.Select(FileDigest).SequenceEqual(plan.Build.Hashes))
            return null;
        string session = SessionDirectory(game, reports);
        string active = Path.Combine(session, "active.json");
        if (File.Exists(active)) return null;
        var files = plan.Files.Select(file =>
            (File: file, Live: LaunchDestination(game, file.Name), Ready: Path.Combine(next, file.Name))).ToArray();
        try
        {
            // Verify one complete batch before touching any installed resources.
            if (!files.AsParallel().WithDegreeOfParallelism(6).All(file =>
                IsLaunchFileReady(file.File, file.Live, file.Ready))) return null;
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions.All(ex => ex is IOException or UnauthorizedAccessException))
        {
            return null;
        }
        if (!buildFiles.Select(BuildStamp).SequenceEqual(buildStamps) ||
            (beforeGame ? GameSession.ObserveUpdater().HasWindow : GameSession.IsRunning("NGM64")))
            return null;

        long validatedAt = elapsed.ElapsedMilliseconds;
        progress("正在替换已准备的整包汉化资源…");
        WriteAtomic(active, JsonSerializer.SerializeToUtf8Bytes(plan.Session, Json));
        var replaced = new ConcurrentBag<(LaunchFile File, string Live, string Ready)>();
        try
        {
            var bootFiles = files.Where(file => file.File.Name == EquipmentName ||
                file.File.Name.EndsWith(".bytes", StringComparison.Ordinal) ||
                file.File.Name.StartsWith("ui_prefab_messagebox", StringComparison.Ordinal));
            foreach (var file in bootFiles) Replace(file);
            Parallel.ForEach(files.Except(bootFiles), new ParallelOptions { MaxDegreeOfParallelism = 3 }, Replace);
        }
        catch
        {
            string backup = BackupDirectory(session, plan.Session);
            foreach (var file in replaced)
            {
                string original = Path.Combine(backup, file.File.Name);
                if (FileDigest(file.Live) != file.File.Patched || FileDigest(original) != file.File.Original)
                    throw new IOException("替换失败，请等待助手还原原版资源。");
                string rollback = file.Ready + ".rollback-" + Guid.NewGuid().ToString("N");
                File.Copy(original, rollback);
                File.Replace(rollback, file.Live, null);
            }
            File.Delete(active);
            throw;
        }
        WriteAtomic(Path.Combine(Path.GetDirectoryName(plan.Report)!, "applied.json"),
            JsonSerializer.SerializeToUtf8Bytes(plan.Summary, Json));
        DebugDiagnostics.Log($"LAUNCH {files.Length} files: validation={validatedAt}ms total={elapsed.ElapsedMilliseconds}ms");
        return new Outcome(plan.Summary, plan.Report);

        void Replace((LaunchFile File, string Live, string Ready) file)
        {
            // Both paths are on the game volume. Rename the prepared file over the destination.
            File.Move(file.Ready, file.Live, overwrite: true);
            replaced.Add(file);
        }
    }

    private static void RearmPreparedLaunch(string game)
    {
        var plan = ReadLaunchPlan(game);
        if (plan == null) return;
        string root = LaunchRoot(game);
        string directory = Path.Combine(root, plan.Id);
        RequireRegular(directory, FileAttributes.Directory);
        string source = Path.Combine(directory, "source");
        string next = Path.Combine(directory, "next");
        RequireRegular(source, FileAttributes.Directory);
        RequireRegular(next, FileAttributes.Directory);
        var files = new LaunchFile[plan.Files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
        {
            var file = plan.Files[i];
            string saved = Path.Combine(source, file.Name);
            string ready = Path.Combine(next, file.Name);
            if (File.Exists(ready))
            {
                if (BuildStamp(ready) == file.Stamp)
                {
                    files[i] = file;
                    return;
                }
                RequireRegular(ready, 0);
            }
            if (FileDigest(saved) != file.Patched) throw new IOException("待命资源校验失败，请重新开启汉化。");
            File.Copy(saved, ready, overwrite: true);
            if (FileDigest(ready) != file.Patched) throw new IOException("启动暂存资源校验失败。");
            files[i] = file with
            {
                Stamp = BuildStamp(ready),
                OriginalStamp = VerifiedOriginalStamp(LaunchDestination(game, file.Name), file.Original)
            };
        });
        WriteAtomic(Path.Combine(root, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(plan with { Files = files }, Json));
    }

    private static string OriginalChangeStamp(string path)
    {
        RequireRegular(path, 0);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandleEx(file, 0, out var info, (uint)Marshal.SizeOf<FileBasicInfo>()) && info.Changed != 0
            ? $"{info.Created}:{info.Written}:{info.Changed}:{RandomAccess.GetLength(file)}"
            : null;
    }

    private static string VerifiedOriginalStamp(string path, string expected)
    {
        string before = OriginalChangeStamp(path);
        if (FileDigest(path) != expected || before != OriginalChangeStamp(path))
            throw new IOException($"原版资源在准备期间发生变化：{Path.GetFileName(path)}");
        return before;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long Created;
        internal long Accessed;
        internal long Written;
        internal long Changed;
        internal uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileBasicInfo info, uint size);
}
