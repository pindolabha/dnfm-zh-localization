using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args is ["--mock-game"])
{
    Console.WriteLine("ready");
    await Task.Delay(Timeout.Infinite);
    return;
}

const string Mask = "test-key";
var root = Path.Combine(Path.GetTempPath(), "dnfm-desktop-test-" + Guid.NewGuid().ToString("N"));
GameSession.FindProcesses = name =>
{
    var fixtures = new List<Process>();
    foreach (var process in Process.GetProcessesByName(name))
    {
        try
        {
            string path = process.MainModule?.FileName;
            if (path != null && Path.GetRelativePath(root, path) is var relative &&
                !Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
            {
                fixtures.Add(process);
                continue;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        process.Dispose();
    }
    return fixtures.ToArray();
};
try
{
    var assembly = typeof(LocalizationJob).Assembly;
    var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
    foreach (var name in assembly.GetManifestResourceNames())
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        Require(metadata.TryGetValue("LocalizationHash." + name, out var hash) &&
            hash == Convert.ToHexString(SHA256.HashData(stream)), $"Published resource identity differs for {name}");
    }
    var applied = CreateFixture(root, "apply");
    var alternate = CreateFixture(root, "alternate");
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { },
        _ => throw new Exception("Cold launch attempted to generate scripts"),
        () => File.OpenRead(applied.Memory), afterUpdater: true, sessionMode: true) == null,
        "Closing the updater must not start preparing a cold UI bundle");
    Require(GameDirectory.Detect(applied.Game, [alternate.Game], () => throw new Exception("Unexpected install search")).Path == applied.Game,
        "Saved selection was not preferred");
    Require(GameDirectory.Detect("relative", [applied.Game], () => throw new Exception("Unexpected install search")).Path == applied.Game,
        "A unique running game was not preferred");
    Require(GameDirectory.Detect(null, [], () => [applied.Game, applied.Game + Path.DirectorySeparatorChar]).Path == applied.Game,
        "Duplicate locations were treated as separate installs");
    Require(GameDirectory.Detect(null, [], () => [applied.Game, alternate.Game]) is { Path: null, Multiple: true },
        "Multiple valid installations should require manual selection");
    Require(GameDirectory.Detect(null, [], () => [root]) is { Path: null, Multiple: false },
        "An invalid location was treated as a game directory");
    Console.WriteLine("Passed: game directory priority, deduplication, ambiguity, and missing-install fallback.");
    byte[] originalGroup = File.ReadAllBytes(applied.Group), originalIndex = File.ReadAllBytes(applied.Index);
    var guard = new GuardSchedule();
    guard.Settle("applied");
    Require(guard.IsSettled("applied") && !guard.IsSettled("changed") &&
        guard.Observe(false, true, "applied") == GuardSchedule.Action.None &&
        guard.Observe(true, false, null) == GuardSchedule.Action.WaitForUpdater &&
        !guard.IsSettled("applied") &&
        guard.Observe(false, true, "original") == GuardSchedule.Action.RefreshAfterUpdater &&
        guard.Observe(false, false, "original") == GuardSchedule.Action.RefreshAfterUpdater,
        "Updater exit must refresh regardless of whether the game is already running");
    guard.Settle("applied");
    Require(guard.Observe(false, true, "unexpected") == GuardSchedule.Action.WaitForGame &&
        guard.Observe(false, false, "unexpected") == GuardSchedule.Action.Refresh,
        "Without a completed updater session, refresh must wait for the game to exit");
    guard.Reset();
    Require(guard.Observe(true, false, null) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(true, false, null, updaterWindow: true) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(true, false, null) == GuardSchedule.Action.RefreshBeforeGame &&
        guard.Observe(true, true, null) == GuardSchedule.Action.RefreshBeforeGame,
        "Window closure must trigger refresh even when the game has started");
    guard.AppliedBeforeGame();
    Require(guard.Observe(true, true, null) == GuardSchedule.Action.None &&
        guard.Observe(false, true, "applied") == GuardSchedule.Action.RefreshAfterUpdater,
        "After early application, wait for updater exit before verifying again");
    LocalizationJob.PreparedBuild preparedBuild = null;
    var result = LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => Mask, () => File.OpenRead(applied.Memory),
        onBuildVerified: build => preparedBuild = build);
    Require(result.Summary is { ChangedRows: 1, ChangedTables: 1, UnmatchedRows: 4, ChangedSourceRows: 1, PreservedRows: 1 }, "Incorrect summary");
    using var report = JsonDocument.Parse(File.ReadAllText(result.Report));
    var rows = report.RootElement.EnumerateArray().ToDictionary(entry => entry.GetProperty("key").GetString());
    Require(rows.Count == 5 && rows["Added"].GetProperty("reason").GetString() == "missingTranslation" &&
        rows["Changed"].GetProperty("reason").GetString() == "changedSource" &&
        rows["Changed"].GetProperty("previousTranslation").GetString() == "继续", "Incorrect pending rows");
    var updatedIndex = ScriptBlockReader.Read(File.ReadAllBytes(applied.Index));
    var updatedGroup = File.ReadAllBytes(applied.Group);
    string firstTable = Encoding.UTF8.GetString(StrTable.Transform(ScriptBlockReader.Read(updatedGroup[..BitConverter.ToInt32(updatedIndex, 26)]), Mask));
    Require(firstTable == "Known>装备栏 {0}\r\nChanged>새 문구\r\nAdded>신규\r\nBadFormat>보상 {0}\r\nData>123\r\n", "Unexpected written text");
    var repeat = LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => throw new Exception("Rescanned patched data"), () => File.OpenRead(applied.Memory));
    Require(repeat.AlreadyApplied && repeat.Report == result.Report, "Repeat click did not reuse the original report");
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, verifyOnly: true,
        openMemory: () => File.OpenRead(applied.Memory))?.AlreadyApplied == true, "Read-only verification missed the installed pack");
    File.WriteAllBytes(applied.Group, originalGroup);
    File.WriteAllBytes(applied.Index, originalIndex);
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, verifyOnly: true,
        openMemory: () => File.OpenRead(applied.Memory)) == null, "Read-only verification mistook original resources for a patch");
    Require(File.ReadAllBytes(applied.Group).SequenceEqual(originalGroup), "Read-only verification wrote to the install");
    File.WriteAllBytes(applied.Index, [0]);
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => throw new Exception("Early path rebuilt"),
        () => File.OpenRead(applied.Memory), beforeGame: true, preparedBuild: preparedBuild) == null &&
        File.ReadAllBytes(applied.Group).SequenceEqual(originalGroup), "Early refresh accepted a partial script pair");
    File.WriteAllBytes(applied.Index, originalIndex);
    var early = LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => throw new Exception("Early path rebuilt"),
        () => File.OpenRead(applied.Memory), beforeGame: true, preparedBuild: preparedBuild);
    Require(early?.Summary.ChangedRows == 1 && File.ReadAllBytes(applied.Group).SequenceEqual(updatedGroup),
        "Early refresh did not use the prepared build and matching cache");
    File.WriteAllBytes(applied.Group, originalGroup);
    File.WriteAllBytes(applied.Index, originalIndex);
    var restored = LocalizationJob.Run(applied.Game, applied.Reports, _ => { },
        _ => throw new Exception("Restored originals should reuse the verified cache"), () => File.OpenRead(applied.Memory));
    Require(restored.Summary.ChangedRows == 1 && File.ReadAllBytes(applied.Group).SequenceEqual(updatedGroup),
        "Cache did not reapply the exact patch after reset");
    File.WriteAllBytes(applied.Group, originalGroup);
    File.WriteAllBytes(applied.Index, originalIndex);
    File.AppendAllText(Path.Combine(applied.Game, "GameAssembly.dll"), "new build");
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => throw new Exception("Early path rebuilt"),
        () => File.OpenRead(applied.Memory), beforeGame: true, preparedBuild: preparedBuild) == null &&
        File.ReadAllBytes(applied.Group).SequenceEqual(originalGroup), "Early refresh used preparation for a changed build");
    Require(LocalizationJob.Run(applied.Game, applied.Reports, _ => { },
        _ => throw new Exception("Updated client generated scripts in the launch window"),
        () => File.OpenRead(applied.Memory), afterUpdater: true) == null &&
        File.ReadAllBytes(applied.Group).SequenceEqual(originalGroup), "The updater exit generated an unprepared build");
    bool rebuilt = false;
    var newBuild = LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => { rebuilt = true; return Mask; }, () => File.OpenRead(applied.Memory));
    Require(rebuilt && newBuild.Summary.ChangedRows == 1, "A new build should invalidate the cache");
    Console.WriteLine("Passed: guard ordering, non-writing verification, cached reapply, and build invalidation.");

    var empty = CreateFixture(root, "empty");
    string before = Fingerprint(empty.Group), indexBefore = Fingerprint(empty.Index);
    File.WriteAllText(empty.Memory, "{}");
    var noChanges = LocalizationJob.Run(empty.Game, empty.Reports, _ => { }, _ => Mask, () => File.OpenRead(empty.Memory));
    Require(noChanges.Summary is { ChangedRows: 0, UnmatchedRows: 7 } && File.Exists(noChanges.Report), "No-match run did not export pending");
    Require(Fingerprint(empty.Group) == before && Fingerprint(empty.Index) == indexBefore, "No-match run wrote game files");

    var modified = CreateFixture(root, "modified");
    Expect<IOException>(() => LocalizationJob.Run(modified.Game, modified.Reports, message =>
    {
        if (message.Contains("写入")) File.AppendAllText(modified.Index, "external update");
    }, _ => Mask, () => File.OpenRead(modified.Memory)));
    Require(Fingerprint(modified.Group) == before && Fingerprint(modified.Index) != indexBefore, "A concurrent file edit was overwritten");

    var locked = CreateFixture(root, "locked");
    using (File.Open(locked.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
        Expect<IOException>(() => LocalizationJob.Run(locked.Game, locked.Reports, _ => { }, _ => Mask, () => File.OpenRead(locked.Memory)));
    Require(Fingerprint(locked.Group) == before && Fingerprint(locked.Index) == indexBefore &&
        Directory.GetFiles(Path.GetDirectoryName(locked.Group)).Length == 2, "Second-file failure left an inconsistent pair or staging files");

    var session = CreateFixture(root, "session");
    LocalizationJob.PreparedBuild sessionBuild = null;
    var ready = LocalizationJob.Run(session.Game, session.Reports, _ => { }, _ => Mask, () => File.OpenRead(session.Memory),
        onBuildVerified: build => sessionBuild = build, prepareOnly: true, sessionMode: true);
    Require(ready.Summary.ChangedRows == 1 && Fingerprint(session.Group) == before && Fingerprint(session.Index) == indexBefore &&
        !LocalizationJob.HasSession(session.Game, session.Reports), "Preparing a session must leave the originals installed");
    string planPath = Path.Combine(session.Game, "DNFM_Data", ".dnfm-prepared", "plan.json");
    string preparedPlan = File.ReadAllText(planPath);
    bool reused = false;
    LocalizationJob.Run(session.Game, session.Reports, status => reused |= status.Contains("复用"),
        _ => throw new Exception("Unchanged preparation rebuilt the scripts"), () => File.OpenRead(session.Memory),
        prepareOnly: true, sessionMode: true);
    Require(reused && File.ReadAllText(planPath) == preparedPlan, "Repeated preparation discarded the existing staged resources");
    void ApplySession() => LocalizationJob.Run(session.Game, session.Reports, _ => { }, _ => throw new Exception("Session should use its cache"),
        () => throw new Exception("Launch should not open translation memory"), beforeGame: true, preparedBuild: sessionBuild, sessionMode: true);
    string scriptDir = Path.GetDirectoryName(session.Group)!;
    string[] StagedScripts() => Directory.GetFiles(scriptDir, ".dnfm-*.tmp")
        .Where(p => !p.EndsWith(".original.tmp", StringComparison.Ordinal)).ToArray();
    string[] RestoreScripts() => Directory.GetFiles(scriptDir, ".dnfm-*.original.tmp");
    void PrepareAgain() => LocalizationJob.Run(session.Game, session.Reports, _ => { }, _ => Mask,
        () => File.OpenRead(session.Memory), prepareOnly: true, sessionMode: true);
    var staged = StagedScripts();
    var originals = RestoreScripts();
    var groupTime = File.GetLastWriteTimeUtc(session.Group);
    Require(originals.Length == 2 && originals.Select(Fingerprint).Order().SequenceEqual(new[] { before, indexBefore }.Order()),
        "Original temps do not match the installed scripts");
    Require(staged.Length == 2 && staged.Any(p => File.ReadAllBytes(p).SequenceEqual(updatedGroup)),
        "The launch files must be staged next to their destinations");
    string unrelated = Path.Combine(scriptDir, ".dnfm-unrelated.tmp");
    File.WriteAllText(unrelated, "unrelated");
    File.Delete(staged[1]);
    ApplySession();
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore, "A deleted stage must reject the entire batch");
    PrepareAgain();
    Require(!File.Exists(staged[0]) && originals.All(p => !File.Exists(p)) && File.ReadAllText(unrelated) == "unrelated",
        "Only the superseded generation's staged files should be removed");
    File.Delete(unrelated);
    File.Delete(RestoreScripts().First());
    ApplySession();
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore, "Missing Original Temp must reject the entire batch");
    PrepareAgain();
    string tampered = StagedScripts().First();
    var oldTime = File.GetLastWriteTimeUtc(tampered);
    byte[] altered = File.ReadAllBytes(tampered);
    altered[^1] ^= 1;
    File.WriteAllBytes(tampered, altered);
    File.SetLastWriteTimeUtc(tampered, oldTime);
    ApplySession();
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore, "A changed stage with restored write time must reject the batch");
    PrepareAgain();
    using (File.Open(session.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
        Expect<IOException>(ApplySession);
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore && StagedScripts().Length == 2, "Failed install must roll back and rearm");
    var launch = await LocalizationWorker.RunAsync(new(session.Game, session.Reports, AfterUpdater: true, Prepared: sessionBuild));
    Require(launch.Outcome?.Summary.ChangedRows == 1 && launch.Prepared == sessionBuild && StagedScripts().Length == 0 &&
        RestoreScripts().Length == 2,
        "A successful launch should consume its staged files and keep the prepared build");
    Require(LocalizationJob.HasSession(session.Game, session.Reports) && File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup),
        "Session start did not apply the patch and retain a backup record");
    bool consumed = false;
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports, _ =>
        consumed = RestoreScripts().Length == 0 && StagedScripts().Length == 0) == LocalizationJob.RestoreResult.Restored &&
        !LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore, "Session end must restore both originals");
    Require(consumed && StagedScripts().Length == 2 && RestoreScripts().Length == 2 &&
        File.GetLastWriteTimeUtc(session.Group) == groupTime, "Restore did not consume and refill both sets of temps");
    ApplySession();
    File.AppendAllText(RestoreScripts().First(), "corrupt");
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Restored &&
        Fingerprint(session.Group) == before && Fingerprint(session.Index) == indexBefore &&
        RestoreScripts().Select(Fingerprint).Order().SequenceEqual(new[] { before, indexBefore }.Order()),
        "Damaged original temp was used instead of recovering from the independent backup");
    ApplySession();
    using (File.Open(session.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
        Expect<IOException>(() => LocalizationJob.RestoreSession(session.Game, session.Reports));
    Require(LocalizationJob.HasSession(session.Game, session.Reports) && File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup),
        "Failed restore did not roll back or retain its recovery record");
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Restored &&
        Fingerprint(session.Group) == before && Fingerprint(session.Index) == indexBefore, "Restore retry failed");
    Console.WriteLine("Passed: dual temps, restore by rename, backup fallback, locked restore and retry.");
    ApplySession();
    File.AppendAllText(session.Index, "external update");
    string changedIndex = Fingerprint(session.Index);
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Changed &&
        Fingerprint(session.Index) == changedIndex && File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup),
        "Session restore overwrote a changed resource or restored only one of the pair");
    File.WriteAllBytes(session.Group, originalGroup);
    File.WriteAllBytes(session.Index, originalIndex);
    ApplySession();
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before,
        "A consumed batch must be prepared again after an external edit");
    LocalizationJob.Run(session.Game, session.Reports, _ => { }, _ => Mask, () => File.OpenRead(session.Memory),
        onBuildVerified: build => sessionBuild = build, prepareOnly: true, sessionMode: true);
    ApplySession();
    Require(LocalizationJob.HasSession(session.Game, session.Reports), "Re-preparing did not recover the session");
    string assemblyPath = Path.Combine(session.Game, "GameAssembly.dll");
    DateTime assemblyTime = File.GetLastWriteTimeUtc(assemblyPath);
    var assemblyBytes = File.ReadAllBytes(assemblyPath);
    assemblyBytes[0] ^= 1;
    File.WriteAllBytes(assemblyPath, assemblyBytes);
    File.SetLastWriteTimeUtc(assemblyPath, assemblyTime);
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Changed &&
        File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup), "An old session overwrote a new build");
    Console.WriteLine("Passed: session preparation is read-only, repeated apply-and-restore, changed scripts and builds left untouched.");

    if (Environment.GetEnvironmentVariable("DNFM_TEST_EQUIPMENT_ORIGINAL") is { Length: > 0 } equipmentOriginal)
    {
        var equipment = CreateFixture(root, "equipment");
        string asset = Path.Combine(equipment.Game, "DNFM_Data", "resources.assets");
        File.Copy(equipmentOriginal, asset);
        string original = Fingerprint(asset);
        using var pack = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack")
            ?? throw new Exception("Expected bundled UI resources");
        using var zip = new ZipArchive(pack);
        using var payload = zip.GetEntry("resources.assets").Open();
        string patched = Convert.ToHexString(SHA256.HashData(payload));
        const string atlasName = "ui_atlas_contents_event.npk";
        string atlas = Path.Combine(equipment.Game, "DNFM_Data", "StreamingAssets", "bundles", atlasName);
        Directory.CreateDirectory(Path.GetDirectoryName(atlas));
        File.Copy(Path.Combine(Path.GetDirectoryName(equipmentOriginal), atlasName), atlas);
        string atlasOriginal = Fingerprint(atlas);
        Require(zip.GetEntry(atlasName) == null, "A generated atlas was embedded in the desktop UI pack");
        using var atlasCatalog = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
        using var atlasFiles = JsonDocument.Parse(atlasCatalog);
        string atlasPatched = atlasFiles.RootElement.EnumerateArray()
            .Single(entry => entry.GetProperty("Name").GetString() == atlasName).GetProperty("Patched").GetString().ToUpperInvariant();
        LocalizationJob.PreparedBuild equipmentBuild = null;
        LocalizationJob.Run(equipment.Game, equipment.Reports, _ => { }, _ => Mask,
            () => File.OpenRead(equipment.Memory), prepareOnly: true, sessionMode: true,
            onBuildVerified: build => equipmentBuild = build);
        Require(Fingerprint(asset) == original && Fingerprint(atlas) == atlasOriginal,
            "UI preparation modified the live fixture");

        LocalizationJob.Outcome ApplyEquipment() => LocalizationJob.Run(equipment.Game, equipment.Reports, _ => { }, _ => Mask,
            () => File.OpenRead(equipment.Memory), beforeGame: true, preparedBuild: equipmentBuild, sessionMode: true);
        using (File.Open(equipment.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
            Expect<IOException>(() => ApplyEquipment());
        Require(Fingerprint(asset) == original && Fingerprint(atlas) == atlasOriginal && Fingerprint(equipment.Group) == before &&
            !LocalizationJob.HasSession(equipment.Game, equipment.Reports), "Equipment did not roll back with the script pair");

        ApplyEquipment();
        Require(Fingerprint(asset) == patched && Fingerprint(atlas) == atlasPatched && Fingerprint(equipment.Group) != before,
            "Equipment and images did not apply with the script pair");
        File.WriteAllBytes(equipment.Index, originalIndex);
        Require(LocalizationJob.RestoreSession(equipment.Game, equipment.Reports) == LocalizationJob.RestoreResult.Restored &&
            Fingerprint(asset) == original && Fingerprint(atlas) == atlasOriginal && Fingerprint(equipment.Group) == before,
            "Session did not restore equipment, images and scripts after the index had already reverted");

        File.AppendAllText(asset, "another game version");
        string unknown = Fingerprint(asset);
        Require(ApplyEquipment() == null, "The verified Chinese-font cache was reused with an unknown font");
        LocalizationJob.Run(equipment.Game, equipment.Reports, _ => { }, _ => Mask,
            () => File.OpenRead(equipment.Memory), prepareOnly: true, sessionMode: true,
            onBuildVerified: build => equipmentBuild = build);
        ApplyEquipment();
        Require(Fingerprint(asset) == unknown && Fingerprint(atlas) == atlasPatched && Fingerprint(equipment.Group) != before,
            "An unsupported equipment asset changed or blocked compatible patches");
        Require(LocalizationJob.RestoreSession(equipment.Game, equipment.Reports) == LocalizationJob.RestoreResult.Restored &&
            Fingerprint(asset) == unknown && Fingerprint(atlas) == atlasOriginal, "Session restore overwrote an unsupported equipment asset");

        File.AppendAllText(atlas, "different container, same source pixels");
        string repackedAtlas = Fingerprint(atlas);
        LocalizationJob.Run(equipment.Game, equipment.Reports, _ => { }, _ => Mask,
            () => File.OpenRead(equipment.Memory), prepareOnly: true, sessionMode: true,
            onBuildVerified: build => equipmentBuild = build);
        Require(Fingerprint(atlas) == repackedAtlas, "Atlas generation wrote to the original bundle");
        ApplyEquipment();
        Require(Fingerprint(atlas) == atlasPatched, "Matching sprites were skipped when the atlas fingerprint changed");
        Require(LocalizationJob.RestoreSession(equipment.Game, equipment.Reports) == LocalizationJob.RestoreResult.Restored &&
            Fingerprint(atlas) == repackedAtlas, "Dynamically generated atlas did not restore its exact original");

        string moved = Path.Combine(Path.GetDirectoryName(atlas), "ui_atlas_contents_new_season.npk");
        File.Move(atlas, moved);
        LocalizationJob.Run(equipment.Game, equipment.Reports, _ => { }, _ => Mask,
            () => File.OpenRead(equipment.Memory), prepareOnly: true, sessionMode: true,
            onBuildVerified: build => equipmentBuild = build);
        ApplyEquipment();
        Require(!File.Exists(atlas) && Fingerprint(moved) == atlasPatched, "Renamed atlas did not reuse matching sprite rules");
        Require(LocalizationJob.RestoreSession(equipment.Game, equipment.Reports) == LocalizationJob.RestoreResult.Restored &&
            Fingerprint(moved) == repackedAtlas, "Renamed atlas did not restore to its exact original");
        Console.WriteLine("Passed: UI preparation, transactional install, rollback, restore, and repacked and renamed atlas reuse.");
    }

    var unsupported = CreateFixture(root, "unsupported");
    File.WriteAllBytes(unsupported.Index, Pack([1, 2, 3]));
    Expect<InvalidDataException>(() => LocalizationJob.Run(unsupported.Game, unsupported.Reports, _ => { }, _ => Mask, () => File.OpenRead(unsupported.Memory)));
    Require(Fingerprint(unsupported.Group) == before, "Unsupported input was modified");
    Console.WriteLine("Passed: exact-match application, pending export, repeat run, no-op, concurrent changes, write rollback, invalid index.");
    if (args.Length == 1)
    {
        Require(LocalizationJob.HasBundledMemory, "Expected the tested build to embed its translation memory");
        string copy = Path.Combine(root, "client-copy");
        foreach (string relative in new[] { "DNFM.exe", "GameAssembly.dll", "DNFM_Data/il2cpp_data/Metadata/global-metadata.dat",
            $"DNFM_Data/StreamingAssets/script/{WindowsLocalizationPack.GroupName}",
            $"DNFM_Data/StreamingAssets/script/{WindowsLocalizationPack.IndexName}" })
        {
            string target = Path.Combine(copy, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(Path.Combine(args[0], relative), target);
        }
        string reports = Path.Combine(root, "bundled-reports");
        var knownUi = new List<(string Target, string Original, string Patched)>();
        if (Environment.GetEnvironmentVariable("DNFM_TEST_EQUIPMENT_ORIGINAL") is { Length: > 0 } resourceOriginal)
        {
            using var manifest = typeof(LocalizationJob).Assembly.GetManifestResourceStream("InstallCatalog");
            using var catalog = JsonDocument.Parse(manifest);
            foreach (var entry in catalog.RootElement.EnumerateArray())
            {
                string name = entry.GetProperty("Name").GetString();
                if (name != "resources.assets" && !name.EndsWith(".npk", StringComparison.Ordinal)) continue;
                string target = Path.Combine(copy, entry.GetProperty("Directory").GetString(), name);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(Path.Combine(Path.GetDirectoryName(resourceOriginal), name), target);
                knownUi.Add((target, entry.GetProperty("Original").GetString().ToUpperInvariant(),
                    entry.GetProperty("Patched").GetString().ToUpperInvariant()));
            }
        }
        LocalizationJob.Run(copy, reports, Console.WriteLine, prepareOnly: true, sessionMode: true);
        Require(knownUi.All(entry => Fingerprint(entry.Target) == entry.Original),
            "Preparation must leave all installed UI assets at their original hashes");
        var bundled = LocalizationJob.Run(copy, reports, Console.WriteLine,
            _ => throw new Exception("The launch window attempted to rebuild scripts"), afterUpdater: true, sessionMode: true);
        Require(bundled.Summary.ChangedRows > 0 && File.Exists(bundled.Report), "Bundled localization did not apply");
        if (knownUi.Count > 0)
        {
            var labels = ReadTownHud(copy);
            Require(bundled.Summary.FallbackRows == 0 &&
                labels["UI_HUD_BUTTON_TITLE_PASS_HUB"] == "战令" &&
                labels["UI_HUD_BUTTON_TITLE_MAIL"] == "邮箱" &&
                labels["UI_HUD_BUTTON_TITLE_SHOP"] == "商店" &&
                labels["UI_HUD_BUTTON_TITLE_INVENTORY"] == "背包",
                "Town HUD still falls back to Korean with the translated font");
        }
        Require(knownUi.All(entry => Fingerprint(entry.Target) == entry.Patched), "Bundled UI files did not all apply");
        Require(LocalizationJob.RestoreSession(copy, reports) == LocalizationJob.RestoreResult.Restored &&
            knownUi.All(entry => Fingerprint(entry.Target) == entry.Original), "Bundled UI files did not all restore");
        if (knownUi.Count > 0)
        {
            var stockFont = LocalizationJob.Run(copy, reports, _ => { });
            Require(stockFont.Summary.FallbackRows > 0 &&
                bundled.Summary.ChangedRows > stockFont.Summary.ChangedRows &&
                ReadTownHud(copy)["UI_HUD_BUTTON_TITLE_PASS_HUB"] == "패스",
                "Stock and translated fonts must select different HUD text");
        }
        Console.WriteLine($"Bundled application on client copy: {bundled.Summary.ChangedRows:N0} applied; {bundled.Summary.UnmatchedRows + bundled.Summary.ChangedSourceRows:N0} pending.");
        Console.WriteLine($"Bundled UI verified on client copy: {knownUi.Count} assets applied and restored.");
    }
    if (!GameSession.IsRunning("DNFM"))
    {
        // Run copies of this test executable under the game's name, in disposable directories.
        string name = "DNFM.exe";
        const string arguments = "--mock-game";
        foreach (string game in new[] { applied.Game, alternate.Game })
        {
            foreach (string dependency in Directory.EnumerateFiles(AppContext.BaseDirectory).Where(file =>
                Path.GetExtension(file) is ".dll" or ".json"))
                File.Copy(dependency, Path.Combine(game, Path.GetFileName(dependency)));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "DnfmLocalization.Tests.exe"), Path.Combine(game, name), overwrite: true);
        }
        // The mock executable changes the build fingerprint; prime the cache for that build before launching.
        File.WriteAllBytes(applied.Group, originalGroup);
        File.WriteAllBytes(applied.Index, originalIndex);
        LocalizationJob.PreparedBuild mockBuild = null;
        LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => Mask, () => File.OpenRead(applied.Memory),
            onBuildVerified: build => mockBuild = build, prepareOnly: true);
        using var selected = Process.Start(new ProcessStartInfo(Path.Combine(applied.Game, name), arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        using var other = Process.Start(new ProcessStartInfo(Path.Combine(alternate.Game, name), arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        try
        {
            Require(await selected.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) != null &&
                await other.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) != null, "Mock processes did not start");
            File.WriteAllBytes(applied.Group, originalGroup);
            File.WriteAllBytes(applied.Index, originalIndex);
            Expect<IOException>(() => LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => Mask,
                () => File.OpenRead(applied.Memory)));
            if (!GameSession.IsRunning("NGM64"))
            {
                string mockUpdater = Path.Combine(applied.Game, "NGM64.exe");
                File.Copy(Path.Combine(applied.Game, name), mockUpdater);
                using var updater = Process.Start(new ProcessStartInfo(mockUpdater, arguments)
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
                try
                {
                    Require(await updater.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "ready",
                        "Mock updater did not start");
                    Expect<IOException>(() => LocalizationJob.Run(applied.Game, applied.Reports, _ => { }, _ => Mask,
                        () => File.OpenRead(applied.Memory), afterUpdater: true));
                    Require(Fingerprint(applied.Group) == before && Fingerprint(applied.Index) == indexBefore,
                        "Guard modified files while waiting for updater exit");
                    var afterWindow = LocalizationJob.Run(applied.Game, applied.Reports, _ => { },
                        _ => throw new Exception("Expected a cached refresh"), () => File.OpenRead(applied.Memory),
                        beforeGame: true, preparedBuild: mockBuild);
                    Require(afterWindow?.Summary.ChangedRows == 1 && !selected.HasExited && !updater.HasExited &&
                        File.ReadAllBytes(applied.Group).SequenceEqual(updatedGroup),
                        "A closed update window must allow replacing the verified pair with the game running");
                    File.WriteAllBytes(applied.Group, originalGroup);
                    File.WriteAllBytes(applied.Index, originalIndex);
                }
                finally
                {
                    if (!updater.HasExited) { updater.Kill(); updater.WaitForExit(); }
                }
                var duringPlay = LocalizationJob.Run(applied.Game, applied.Reports, _ => { },
                    _ => throw new Exception("Expected a cached refresh"), () => File.OpenRead(applied.Memory), afterUpdater: true);
                Require(duringPlay.Summary.ChangedRows == 1 && !selected.HasExited &&
                    File.ReadAllBytes(applied.Group).SequenceEqual(updatedGroup),
                    "Updater exit did not restore the verified patch while the game was still running");
                Console.WriteLine("Passed: no writes during updating; patched the resources immediately afterward with a game running.");
            }
            else Console.WriteLine("Skipped updater transition test because NGM64 is running.");
            Expect<GameSession.CloseGameException>(() => GameSession.CloseSelectedGameAsync(applied.Game).GetAwaiter().GetResult());
            Require(selected.HasExited && !other.HasExited, "Only the selected process should have been closed");
            await GameSession.CloseSelectedGameAsync(alternate.Game);
            Require(other.HasExited, "The explicitly selected alternate process should have been closed");
            Console.WriteLine("Passed: confirmed forced close targets only the selected path.");
        }
        finally
        {
            foreach (var process in new[] { selected, other })
                if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
        }
    }
    else Console.WriteLine("Skipped process-close test because DNFM is running.");
}
finally
{
    for (int attempt = 0; Directory.Exists(root); attempt++)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception ex) when (attempt < 8 && ex is (IOException or UnauthorizedAccessException))
        {
            await Task.Delay(250);
        }
    }
}

static (string Game, string Group, string Index, string Memory, string Reports) CreateFixture(string root, string name)
{
    string fixture = Path.Combine(root, name);
    string game = Path.Combine(fixture, "game");
    string scripts = Path.Combine(game, "DNFM_Data", "StreamingAssets", "script");
    string metadata = Path.Combine(game, "DNFM_Data", "il2cpp_data", "Metadata");
    Directory.CreateDirectory(scripts);
    Directory.CreateDirectory(metadata);
    File.WriteAllText(Path.Combine(game, "DNFM.exe"), "test executable placeholder");
    File.WriteAllText(Path.Combine(game, "GameAssembly.dll"), "test assembly placeholder");
    File.WriteAllText(Path.Combine(metadata, "global-metadata.dat"), "test metadata placeholder");
    ulong[] ids = [17095413980721061292UL, 3581813010790274758UL, 12111912313159667006UL, 14966726418525964176UL];
    string[] texts = ["Known>장비 {0}\r\nChanged>새 문구\r\nAdded>신규\r\nBadFormat>보상 {0}\r\nData>123\r\n",
        "OtherA>퀘스트\n", "OtherB>보상\n", "OtherC>스킬\n"];
    string groupPath = Path.Combine(scripts, WindowsLocalizationPack.GroupName);
    string indexPath = Path.Combine(scripts, WindowsLocalizationPack.IndexName);
    var index = new byte[8 + 22 * ids.Length];
    BitConverter.GetBytes(0x53485632).CopyTo(index, 0);
    BitConverter.GetBytes(ids.Length).CopyTo(index, 4);
    using var group = new MemoryStream();
    for (int i = 0; i < ids.Length; i++)
    {
        int row = 8 + 22 * i;
        var block = Pack(StrTable.Transform(Encoding.UTF8.GetBytes(texts[i]), Mask));
        BitConverter.GetBytes(ids[i]).CopyTo(index, row);
        BitConverter.GetBytes(1).CopyTo(index, row + 10);
        BitConverter.GetBytes((int)group.Position).CopyTo(index, row + 14);
        BitConverter.GetBytes(block.Length).CopyTo(index, row + 18);
        group.Write(block);
    }
    File.WriteAllBytes(groupPath, group.ToArray());
    File.WriteAllBytes(indexPath, Pack(index));
    string memory = Path.Combine(fixture, "translation-memory.json");
    File.WriteAllText(memory, """
        { "17095413980721061292": {
            "Known": ["장비 {0}", "装备栏 {0}"],
            "Changed": ["이어서", "继续"],
            "BadFormat": ["보상 {0}", "奖励"]
        } }
        """);
    return (game, groupPath, indexPath, memory, Path.Combine(fixture, "reports"));
}

static byte[] Pack(byte[] data)
{
    using var output = new MemoryStream();
    output.WriteByte((byte)(Math.Min(data.Length, 15) * 16));
    if (data.Length >= 15)
    {
        int length = data.Length - 15;
        for (; length >= 255; length -= 255) output.WriteByte(255);
        output.WriteByte((byte)length);
    }
    output.Write(data);
    output.Write(BitConverter.GetBytes(data.Length));
    return output.ToArray();
}

static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

static Dictionary<string, string> ReadTownHud(string game)
{
    const ulong hudTableId = 17095413980721061292;
    const int indexRowSize = 22;
    string files = Path.Combine(game, "DNFM_Data", "StreamingAssets", "script");
    byte[] index = ScriptBlockReader.Read(File.ReadAllBytes(Path.Combine(files, WindowsLocalizationPack.IndexName)));
    byte[] group = File.ReadAllBytes(Path.Combine(files, WindowsLocalizationPack.GroupName));
    int count = BitConverter.ToInt32(index, 4);
    for (int row = 0; row < count; row++)
    {
        int entry = 8 + row * indexRowSize;
        if (BitConverter.ToUInt64(index, entry) != hudTableId || BitConverter.ToInt32(index, entry + 10) != 1) continue;
        int offset = BitConverter.ToInt32(index, entry + 14);
        int size = BitConverter.ToInt32(index, entry + 18);
        var bytes = ScriptBlockReader.Read(group[offset..(offset + size)]);
        return StrTable.ReadPairs(Encoding.UTF8.GetString(StrTable.Transform(bytes, WindowsLocalizationPack.ReadGameMask(game))));
    }
    throw new InvalidDataException("Town HUD string table was not found.");
}
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}
