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

static void CheckIncrementalImages(string root)
{
    const string a = "ui_atlas_a.npk", b = "ui_atlas_b.npk", scene = "ui_scene_empty.npk", removed = "ui_atlas_old.npk";
    var previous = new SortedDictionary<string, string>(StringComparer.Ordinal)
        { [a] = "A", [b] = "B", [scene] = "C", [removed] = "D" };
    string key = LocalizationJob.ImageCacheKey("v1", previous);
    string source = Directory.CreateDirectory(Path.Combine(root, key)).FullName;
    File.WriteAllText(Path.Combine(source, a), "translated");
    var patch = new { originalSha256 = "a", patchedSha256 = Fingerprint(Path.Combine(source, a)) };
    var journal = Path.Combine(source, "render-progress.jsonl");
    object[] items = [
        new object[] { a, "recipe", false, new object[] { patch, Array.Empty<string>() } },
        new object[] { b, null, false, new object[] { null, Array.Empty<string>() } },
        new object[] { scene, null, true, new object[] { scene, null, 0, new { }, null } },
        new object[] { removed, null, false, new object[] { null, Array.Empty<string>() } }
    ];
    File.WriteAllText(journal, JsonSerializer.Serialize(new { key, items }));
    const string manifest = "activity-atlases.json";
    File.WriteAllText(Path.Combine(source, manifest), JsonSerializer.Serialize(new {
        patches = new Dictionary<string, object> { [a] = patch }, skipped = Array.Empty<string>(),
        ocr = new { pending = 0 }, batches = new { completed = previous.Count }
    }));
    LocalizationJob.RememberRenderInputs(root, "v1", previous);
    var current = new SortedDictionary<string, string>(previous, StringComparer.Ordinal) {
        [b] = "changed", ["ui_atlas_new.npk"] = "N"
    };
    current.Remove(removed);
    string next = LocalizationJob.ImageCacheKey("v1", current);
    string output = Directory.CreateDirectory(Path.Combine(root, ".partial-" + next)).FullName;
    Require(LocalizationJob.SeedRenderProgress(root, "v2", current, default) == 0, "Revision mismatch");
    File.AppendAllText(journal, " ");
    Require(LocalizationJob.SeedRenderProgress(root, "v1", current, default) == 0, "Corrupt journal reused");
    LocalizationJob.RememberRenderInputs(root, "v1", previous);
    Require(LocalizationJob.SeedRenderProgress(root, "v1", current, default) == 2, "Expected patch and empty scene");
    string seeded = File.ReadAllText(Path.Combine(output, "render-progress.jsonl"));
    Require(seeded.Contains(next) && seeded.Contains("recipe") && seeded.Contains(scene) &&
        !seeded.Contains(b) && !seeded.Contains(removed), "Wrong seed membership");
    Require(LocalizationJob.SeedRenderProgress(root, "v1", current, default) == 0, "Resume journal overwritten");
    LocalizationJob.RetireImageCaches(root, next);
    Require(Directory.Exists(source), "Last good cache removed before promotion");
    string final = Path.Combine(root, next);
    Directory.Move(output, final);
    File.Copy(Path.Combine(source, manifest), Path.Combine(final, manifest));
    string foreign = Directory.CreateDirectory(Path.Combine(root, new string('A', 64))).FullName;
    File.Copy(Path.Combine(source, manifest), Path.Combine(foreign, manifest));
    File.WriteAllText(Path.Combine(foreign, "user.txt"), "keep");
    LocalizationJob.RetireImageCaches(root, next);
    Require(!Directory.Exists(source) && File.Exists(Path.Combine(foreign, "user.txt")) &&
        File.ReadAllText(Path.Combine(final, a)) == "translated", "Wrong cache retired");
    Console.WriteLine("Passed: incremental patches, empty scenes, changes, additions, removal, resume and retirement.");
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
    CheckAppearanceRefresh(assembly);
    await ComponentTests.Check(Path.Combine(root, "components"));
    CheckIncrementalImages(Path.Combine(root, "incremental-images"));
    var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
    foreach (var name in assembly.GetManifestResourceNames())
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        Require(metadata.TryGetValue("LocalizationHash." + name, out var hash) &&
            hash == Convert.ToHexString(SHA256.HashData(stream)), $"Published resource identity differs for {name}");
    }
    const string elementRows = "\uFEFF557>수속성 강화\r\n664>명속성 강화\n1158>화속성 강화 {0}\r\n" +
        "329001>수속성 강화 {0}\n329002>암속성 강화";
    Require(UnityTextResources.TranslateLabels(elementRows) ==
        "\uFEFF557>冰属性强化\r\n664>光属性强化\n1158>火属性强化 {0}\r\n329001>冰属性强化 {0}\n329002>暗属性强化",
        "Repeated and rekeyed element labels must retain the BOM, line breaks and value placeholders");
    Require(UnityTextResources.TranslateLabels("557>명속성 강화\n329001>수속성 강화\n329001>화속성 강화\n" +
        "329002>수속성 강화 {1}\nlabel>화속성 강화\n329003>화속성 강화 추가") == null,
        "Changed, duplicate, nonnumeric or partial rows must not reuse an enchantment label");

    const string titleSample = "<special=`추가 조작`><skilllink=905>疾风打</skilllink></special>" +
        @"\n<special=`1초 충전`><color=#e99920><float1>%%</color></special>";
    Require(WindowsLocalizationPack.TranslateSkillTitles(titleSample) ==
        "<special=`追加操作`><skilllink=905>疾风打</skilllink></special>" +
        @"\n<special=`蓄力1秒`><color=#e99920><float1>%%</color></special>",
        "Skill subtitles lost a link, color, number or line break");
    const string unknownTitle = "<special=`추가 조작 99`>추가 조작<link=`추가 조작`>原文</link></special>";
    Require(WindowsLocalizationPack.TranslateSkillTitles(unknownTitle) == unknownTitle,
        "Only approved complete special titles may change");
    Console.WriteLine("Passed: elemental enchantments, changed and duplicate IDs, linked and numbered skill titles.");

    var applied = CreateFixture(root, "apply");
    // A live guard used to see only script/executable updates. Check a file
    // arrival, in-place update and retirement without touching the script.
    string artGame = Path.Combine(root, "art-only-update");
    string artBundles = Path.Combine(artGame, "DNFM_Data", "StreamingAssets", "bundles");
    Directory.CreateDirectory(artBundles);
    string artFile = Path.Combine(artBundles, "ui_atlas_brand_new_name.npk");
    string previousArt = GameSession.ObserveResources(artGame);
    void RequireArtChange(string description)
    {
        Require(SpinWait.SpinUntil(() => GameSession.ObserveResources(artGame) != previousArt, 5000), description);
        Thread.Sleep(100);
        previousArt = GameSession.ObserveResources(artGame);
    }
    File.WriteAllText(artFile, "new");
    RequireArtChange("Adding an unfamiliar atlas did not wake the guard");
    File.WriteAllText(artFile, "next version");
    RequireArtChange("A replacement atlas did not wake the guard");
    File.Delete(artFile);
    RequireArtChange("Removing an atlas did not wake the guard");
    var unrelatedBundle = Path.Combine(artBundles, "event_character_2027.npk");
    File.WriteAllText(unrelatedBundle, "new non-UI bundle");
    RequireArtChange("A new bundle outside the translated set did not wake the guard");
    var artScripts = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(artBundles)!, "script"));
    File.WriteAllText(Path.Combine(artScripts.FullName, "new_script.bytes"), "new script");
    RequireArtChange("An unrelated script change did not wake the guard");
    var stagedArt = Path.Combine(artBundles, ".dnfm-batch-scene.npk.tmp");
    File.WriteAllText(stagedArt, "staging");
    File.Delete(stagedArt);
    File.WriteAllText(Path.Combine(artBundles, "launcher.log"), "log");
    Require(!SpinWait.SpinUntil(() => GameSession.ObserveResources(artGame) != previousArt, 250),
        "An assistant Temp or launcher log caused a false update");
    File.WriteAllText(stagedArt, "localized");
    string parkedArt = Path.ChangeExtension(stagedArt, ".original.tmp");
    GameSession.ExchangePrepared(stagedArt, unrelatedBundle, parkedArt);
    Require(File.ReadAllText(parkedArt) == "new non-UI bundle", "An exchange failed to retain the original");
    Require(!SpinWait.SpinUntil(() => GameSession.ObserveResources(artGame) != previousArt, 250),
        "The assistant's own Temp rename was counted as an official update");
    File.WriteAllText(unrelatedBundle, "official replacement");
    RequireArtChange("A real update was ignored after the assistant's own rename");
    GameSession.ObserveResources(root); // Release the fixture directory watcher.
    var alternate = CreateFixture(root, "alternate");
    var movedKey = CreateFixture(root, "moved-key");
    File.WriteAllText(movedKey.Memory, """
        { "17095413980721061292": {
            "Former": ["신규", "新增"],
            "First": ["새 문구", "新文本"],
            "Second": ["새 문구", "新文案"],
            "Broken": ["보상 {0}", "奖励"],
            "Known": ["이전", "旧文案"]
        } }
        """);
    var movedResult = LocalizationJob.Run(movedKey.Game, movedKey.Reports, _ => { }, _ => Mask,
        () => File.OpenRead(movedKey.Memory));
    Require(movedResult.Summary is { ChangedRows: 1, ChangedSourceRows: 1, PreservedRows: 1 } &&
        File.ReadAllText(movedResult.Report).Contains("새 문구"), "Renamed keys must have an exact, unique compatible translation");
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
    // Exercise an escaped key, a UTF-8 BOM and a single token larger than
    // the indexer's buffer, then read the tables out of their JSON order.
    using (var split = new MemoryStream())
    {
        split.Write(Encoding.UTF8.GetPreamble());
        split.Write(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, Dictionary<string, string[]>>
        {
            ["3581813010790274758"] = new() { ["OtherA"] = ["퀘스트", "任务"] },
            ["123"] = new() { ["escaped\"key"] = [new string('a', 130000), "未使用"] },
            ["17095413980721061292"] = new() { ["Known"] = ["장비 {0}", "装备 {0}"] }
        }));
        split.Position = 0;
        Require(WindowsLocalizationPack.BuildFromMemory(originalGroup, originalIndex, Mask, split, null).ChangedRows == 2,
            "Incremental memory lookup lost a table across a buffer boundary");
    }
    var firstView = new AssistantState(Ready: true, Finding: false, Directory: null, Applying: false,
        Restoring: false, Guarding: false, Prepared: false, Message: "", Tone: StatusTone.Normal);
    Require(firstView.ChooseFirst && firstView.CanAct && firstView.CanBrowse, "First launch must offer folder selection");
    Require(!(firstView with { Finding = true }).CanAct && !(firstView with { Ready = false }).CanAct,
        "Searching and incomplete builds must disable the main command");
    var idleView = firstView with { Directory = root };
    Require(idleView.Command == "开启汉化" && idleView.CanAct && idleView.CanBrowse, "Detected game is not actionable");
    var activeView = idleView with { Guarding = true, Prepared = true, Tone = StatusTone.Success };
    Require(activeView.Command == "停止守护" && activeView.CanAct && !activeView.CanBrowse, "Guard command mismatch");
    Require(activeView.Heading == "汉化已就绪" && (activeView with { Applying = true }).Heading == "正在准备汉化" &&
        (activeView with { Prepared = false, Tone = StatusTone.Warning }).Heading == "等待汉化",
        "Only a completed, idle preparation can display the ready heading");
    var restoreView = activeView with { Applying = true, Restoring = true };
    Require(restoreView.Busy && !restoreView.CanAct && !restoreView.CanBrowse && restoreView.Heading == "正在还原原版",
        "Restoring resources must take priority over the previous ready state");

    var guard = new GuardSchedule();
    static bool CompleteReport(string json) =>
        JsonSerializer.Deserialize<LocalizationJob.ImageManifest>(json, LocalizationJob.Json).IsComplete(3);
    const string completeReport = """{"patches":{},"skipped":[],"ocr":{"pending":0,"review":5},"batches":{"completed":3}}""";
    Require(CompleteReport(completeReport), "Reviewed or untranslated text is not unprocessed work");
    foreach (string invalid in new[] {
        completeReport.Replace("\"pending\":0", "\"pending\":1"),
        completeReport.Replace("\"pending\":0", "\"failure\":\"interrupted\",\"pending\":0"),
        completeReport.Replace("\"pending\":0,", ""),
        completeReport.Replace("\"completed\":3", "\"completed\":2"),
        completeReport.Replace("\"completed\":3", "\"completed\":4"),
        completeReport.Replace("\"batches\"", "\"other\""), """{"patches":{},"skipped":[],"ocr":{"pending":1}}""" })
        Require(!CompleteReport(invalid), "A partial or failed image manifest passed validation");
    Require(guard.Observe(true, false, null, updaterWindow: true) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(true, false, null) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(false, true, "early") == GuardSchedule.Action.WaitForGame &&
        guard.Observe(false, false, "early") == GuardSchedule.Action.Refresh,
        "Starting early must not install a stale batch while image preparation is incomplete");
    guard.Settle("failed", prepared: false);
    Require(guard.Observe(true, false, null) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(false, false, "failed") == GuardSchedule.Action.Refresh,
        "A settled error must not enable application after the updater exits");
    Console.WriteLine("Passed: complete images required for ready status and launch, including retries and cache checks.");
    Require(LocalizationJob.ImageProgress("18/100/75", true).Contains("18/100，") &&
        LocalizationJob.ImageProgress("18/100/75", true).Contains("75 张"), "Image cursor was lost");
    Require(LocalizationJob.ImageProgress("7/11", false).Contains("封包 7/11"), "Wrong render phase");
    foreach (string invalid in new[] { "142/7/4", "8/14/a", "7/-4/1", "1/10", "2/4/9999999999999" })
        Require(LocalizationJob.ImageProgress(invalid, true) == LocalizationJob.ImageProgress(null, true),
            "Bad progress reached the status bar");
    Directory.CreateDirectory(root);
    foreach (string name in new[] { "ui_scene_futurewindow2.npk", "ui_scene_new_sublayer.npk", "ui_prefab_newdialog.npk",
                                   "ui_prefab.npk", "prefabs_ui.npk", "prefabs_ui_panel.npk" })
        Require(LocalizationJob.IsUiScene(name) && !LocalizationJob.IsImageCandidate(name), "UI text discovery missed " + name);
    foreach (string name in new[] { "ui_futuregallery_card.npk", "ui_freetypeimage_event.npk", "sprite_ugui_button.npk",
                                   "sprite_interface.npk", "sprite_interface3_hud.npk" })
        Require(LocalizationJob.IsImageCandidate(name) && !LocalizationJob.IsUiScene(name), "Image discovery missed " + name);
    foreach (string name in new[] { "ui_shader_new.npk", "ui_mesh.npk", "ui_animation.npk", "ui_material.npk",
                                   "ui_scene_unknown.unity.npk", "sprite_ugui_spine_new.npk", "sound.npk", "prefabs_ui_x.unity.npk",
                                   "prefabs_uikit.npk", "sprite_interfaces.npk", "sprite_interface2_x.unity.npk" })
        Require(!LocalizationJob.IsUiScene(name) && !LocalizationJob.IsImageCandidate(name), "Non-image queued " + name);
    string sameStamp = Path.Combine(root, "ui_atlas_hotfix.npk");
    File.WriteAllText(sameStamp, "first");
    DateTime initialTime = File.GetLastWriteTimeUtc(sameStamp);
    string firstImage = LocalizationJob.ImageContentId(sameStamp);
    File.WriteAllText(sameStamp, "other");
    File.SetLastWriteTimeUtc(sameStamp, initialTime);
    Require(LocalizationJob.ImageContentId(sameStamp) != firstImage, "A same-size, same-time image update was missed");
    File.WriteAllText(sameStamp, "first");
    Require(LocalizationJob.ImageContentId(sameStamp) == firstImage, "Identical art failed to reuse its content key");
    using (var reuse = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, Dictionary<string, string[]>>
    {
        ["17095413980721061292"] = new()
        {
            ["OldName"] = ["장비 {0}", "装备 {0}"],
            ["OldA"] = ["새 문구", "新句子"],
            ["OldB"] = ["새 문구", "新文本"],
            ["OldFormat"] = ["보상 {0}", "奖励"]
        }
    })))
    {
        var rekeyed = WindowsLocalizationPack.BuildFromMemory(originalGroup, originalIndex, Mask, reuse, null);
        Require(rekeyed.ChangedRows == 1 && rekeyed.PendingTranslations.Any(p => p.Key == "Changed") &&
            rekeyed.PreservedRows == 1, "Rekeyed text must be unambiguous and keep all format arguments");
    }
    {
        const string hello = "<snpc::21,0><Rsuser::-1,0>반가워요!";
        const string helloZh = "<snpc::21,0><Rsuser::-1,0>很高兴见到你！";
        const string reply = "<suser::-1,0>새 대사";
        const string reward = "<snpc::42,1>보상 {0} 20개";
        const string rewardZh = "<snpc::42,1>奖励 {0} 20个";
        const string block = hello + @"\n" + reply + @"\n" + reward;
        var current = new Dictionary<string, string> { ["new"] = block };
        var known = new Dictionary<string, string[]>
        {
            ["old"] = [hello + @"\n" + reward, helloZh + @"\n" + rewardZh]
        };
        var turns = new WindowsLocalizationPack.DialogueLines(current, known);
        Require(turns.Resolve(block) == helloZh + @"\n" + reply + @"\n" + rewardZh,
            "A new line must not invalidate independent dialogue turns");
        Require(turns.Resolve(hello + @"\n" + reward) == helloZh + @"\n" + rewardZh &&
            turns.Resolve(hello) == hello, "Only multiline dialogue is eligible for turn reuse");
        string continued = hello + @"\n" + "이어서 나오는 말";
        string speaker = (hello + @"\n" + reply).Replace("::21,", "::22,");
        Require(turns.Resolve(continued) == continued && turns.Resolve(speaker) == speaker,
            "Do not translate a fragment or change speakers");
        foreach (string bad in new[] { rewardZh.Replace("20", "21"), rewardZh.Replace("{0}", "{1}"),
            rewardZh.Replace("::42,", "::23,"), rewardZh.Replace("奖励", "领取"), rewardZh + "\r\n",
            "前缀" + rewardZh })
        {
            known["extra"] = [reward, bad];
            Require(new WindowsLocalizationPack.DialogueLines(current, known).Resolve(block) ==
                helloZh + @"\n" + reply + @"\n" + reward, "Skip conflicting or damaged turns");
        }
        known["extra"] = [reward, rewardZh];
        known["old"] = [hello + @"\n" + reward, helloZh];
        Require(new WindowsLocalizationPack.DialogueLines(current, known).Resolve(block) ==
            hello + @"\n" + reply + @"\n" + rewardZh, "Do not align different line counts");
    }
    Require(LocalizationWorker.IsMemoryPressure(new System.ComponentModel.Win32Exception(1455)) &&
        LocalizationWorker.IsMemoryPressure(new IOException("worker", new OutOfMemoryException())) &&
        LocalizationWorker.IsMemoryPressure(new AggregateException(new OutOfMemoryException())) &&
        LocalizationWorker.IsMemoryStatus(unchecked((int)0xC000012D)) &&
        !LocalizationWorker.IsMemoryPressure(new System.ComponentModel.Win32Exception(5)) &&
        !LocalizationWorker.IsMemoryPressure(new InvalidDataException("unknown build")) &&
        !LocalizationWorker.IsMemoryStatus(1), "Resource pressure must retry without hiding installation errors");
    int starts = 0;
    LocalizationJob.RunRecoverableImageBuild(serial =>
    {
        starts++;
        if (!serial) throw new OutOfMemoryException("injected allocation failure");
    }, () => 0, _ => { }, CancellationToken.None);
    Require(starts == 2, "Failure before the first batch must retry serially");
    int attempts = 0, completedInputs = 0, failures = 0;
    LocalizationJob.RunRecoverableImageBuild(serial =>
    {
        Require(serial == (attempts > 0), "A restarted image worker must use the serial path");
        attempts++;
        completedInputs = attempts switch { 1 => 48, 2 => 768, 3 => 1320, _ => 2288 };
        if (attempts < 4) throw new IOException("Simulate child exit after checkpoint");
    }, () => completedInputs, _ => failures++, CancellationToken.None);
    Require(failures == 3 && attempts == 4 && completedInputs == 2288,
        "Repeated child failures prevented a progressing batch from finishing");
    int stalled = 0;
    Expect<IOException>(() => LocalizationJob.RunRecoverableImageBuild(_ =>
    {
        stalled++;
        throw new IOException("Simulate failure with no progress");
    }, () => 48, _ => { }, CancellationToken.None));
    Require(stalled == 2, "A worker that makes no progress must yield to the idle pass");
    using (var cancelled = new CancellationTokenSource())
    {
        int runs = 0;
        Expect<OperationCanceledException>(() => LocalizationJob.RunRecoverableImageBuild(_ =>
        {
            runs++;
            cancelled.Cancel();
            throw new IOException("Interrupted for launch");
        }, () => 0, _ => { }, cancelled.Token));
        Require(runs == 1, "Cancelling idle work must suppress all retries");
    }
    Console.WriteLine("Passed: repeated exits with progress, no-progress fallback and cancellation.");
    guard.Settle("original", prepared: true);
    Require(guard.IsSettled("original") && !guard.IsSettled("changed") &&
        guard.Observe(false, true, "original") == GuardSchedule.Action.None &&
        guard.Observe(true, false, "original") == GuardSchedule.Action.WaitForUpdater &&
        !guard.IsSettled("original") &&
        guard.Observe(false, true, "original") == GuardSchedule.Action.RefreshAfterUpdater &&
        guard.Observe(false, false, "original") == GuardSchedule.Action.RefreshAfterUpdater,
        "An unchanged updater check must keep the prepared launch available");
    foreach (bool playing in new[] { false, true })
    {
        guard.Settle("v1", prepared: true);
        Require(guard.Observe(true, false, "v1", updaterWindow: true) == GuardSchedule.Action.WaitForUpdater &&
            guard.Observe(true, playing, "v2") == GuardSchedule.Action.RequireRestart &&
            guard.Observe(false, playing, "v2") == GuardSchedule.Action.RequireRestart,
            "An updater changing the prepared snapshot must not launch an old batch");
        guard.Settle("v1", prepared: true);
        Require(guard.Observe(false, playing, "v2") == (playing
                ? GuardSchedule.Action.RequireRestart : GuardSchedule.Action.None),
            "Only a running client should lock the controls before a launcher is seen");
        if (!playing)
            Require(!guard.IsSettled("v1") && guard.Observe(true, false, "v1") == GuardSchedule.Action.RequireRestart,
                "A patch before the launcher must stay invalidated even when restored between polls");
    }
    foreach (bool writes in new[] { false, true })
    {
        guard.Settle("verified", prepared: true);
        Require(guard.Observe(false, false, "external") == GuardSchedule.Action.None &&
            guard.Observe(false, false, "external2") == GuardSchedule.Action.None && guard.Armed &&
            guard.Observe(true, false, "external2", updaterWindow: true) == GuardSchedule.Action.WaitForUpdater &&
            guard.Observe(true, false, "external2", updaterWindow: true) == GuardSchedule.Action.WaitForUpdater,
            "A change before the launcher must leave the ready state alone and not be reported as an update");
        Require(guard.Observe(true, false, writes ? "repaired" : "external2", updaterWindow: writes) ==
                GuardSchedule.Action.RequireRestart,
            "A subsequent patch or an unrepaired change at handoff must block a stale launch");
    }
    guard.Settle("prepared", prepared: true);
    Require(guard.Observe(true, false, "prepared") == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(true, false, "prepared", updaterWindow: true) == GuardSchedule.Action.WaitForUpdater &&
        guard.Observe(true, false, "prepared") == GuardSchedule.Action.RefreshBeforeGame,
        "An unchanged check must allow handoff as soon as the window closes, before the client starts");
    guard.AppliedBeforeGame();
    Require(guard.Observe(true, false, "prepared") == GuardSchedule.Action.None &&
        guard.Observe(true, true, "prepared") == GuardSchedule.Action.None,
        "The same launch must not be applied twice");
    var waitingView = idleView with { WaitingForExit = true, Tone = StatusTone.Warning };
    Require(!waitingView.CanAct && !waitingView.CanBrowse && waitingView.Command == "开启汉化" &&
        waitingView.Heading == "汉化已暂停" && idleView.CanAct &&
        (activeView with { Applying = true, CanCancel = true }).CanAct &&
        !(restoreView with { CanCancel = true }).CanAct, "Paused / cancellable / restoring controls are inconsistent");
    Console.WriteLine("Passed: normal launcher checks, hidden updater, mid-update invalidation and paused controls.");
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

    if (typeof(LocalizationJob).Assembly.GetManifestResourceInfo("BundledImageBuilder") != null)
    {
        var deferred = CreateFixture(root, "deferred");
        string bundleDir = Path.Combine(deferred.Game, "DNFM_Data", "StreamingAssets", "bundles");
        Directory.CreateDirectory(bundleDir);
        File.WriteAllText(Path.Combine(bundleDir, "ui_atlas_test.npk"), "fixture");
        string gameKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deferred.Game.ToUpperInvariant())));
        string reportRoot = Path.Combine(deferred.Reports, gameKey);
        Directory.CreateDirectory(reportRoot);
        // A failed image cache may retain the script work but cannot publish a plan.
        File.WriteAllText(Path.Combine(reportRoot, "images"), "unavailable");
        Expect<LocalizationJob.ImagePreparationException>(() => LocalizationJob.Run(deferred.Game, deferred.Reports,
            _ => { }, _ => Mask, () => File.OpenRead(deferred.Memory), prepareOnly: true, sessionMode: true));
        Expect<LocalizationJob.ImagePreparationException>(() => LocalizationJob.Run(deferred.Game, deferred.Reports, _ => { },
            _ => throw new Exception("Image failure invalidated text cache"),
            () => File.OpenRead(deferred.Memory), prepareOnly: true, sessionMode: true));
        var started = LocalizationJob.Run(deferred.Game, deferred.Reports, _ => { }, afterUpdater: true, sessionMode: true);
        string plan = Path.Combine(deferred.Game, "DNFM_Data", ".dnfm-prepared", "plan.json");
        Require(started == null && !File.Exists(plan) && !LocalizationJob.HasSession(deferred.Game, deferred.Reports) &&
            Fingerprint(deferred.Group) == before && Fingerprint(deferred.Index) == indexBefore,
            "Image failure created or applied a text-only batch");
        Console.WriteLine("Passed: a blocked image cache retains text progress and prevents a text-only launch.");
    }

    var legacy = CreateFixture(root, "legacy");
    void PrepareLegacy() => LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, _ => Mask,
        () => File.OpenRead(legacy.Memory), prepareOnly: true, sessionMode: true);
    string legacyPlan = Path.Combine(legacy.Game, "DNFM_Data", ".dnfm-prepared", "plan.json");
    PrepareLegacy();
    var partial = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(legacyPlan)).AsObject();
    partial["preparedKey"] = partial["preparedKey"].GetValue<string>() + "-images-pending";
    File.WriteAllText(legacyPlan, partial.ToJsonString());
    Require(LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, afterUpdater: true, sessionMode: true) == null &&
        LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, beforeGame: true, sessionMode: true) == null &&
        !LocalizationJob.HasSession(legacy.Game, legacy.Reports) && Fingerprint(legacy.Group) == before,
        "An old text-only plan was applied during launch");
    PrepareLegacy();
    Require(!File.ReadAllText(legacyPlan).Contains("-images-pending"), "Partial batch was reused after restart");
    Require(LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, afterUpdater: true, sessionMode: true) != null,
        "Fresh complete preparation could not replace the deferred batch");
    var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(legacyPlan)).AsObject();
    Require(old.Remove("release"), "Missing release marker");
    File.WriteAllText(legacyPlan, old.ToJsonString());
    Require(LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, _ => Mask, () => File.OpenRead(legacy.Memory),
        verifyOnly: true, sessionMode: true) == null, "A legacy install was marked ready");
    Require(LocalizationJob.RestoreSession(legacy.Game, legacy.Reports) == LocalizationJob.RestoreResult.NeedsPreparation &&
        Fingerprint(legacy.Group) == before && Fingerprint(legacy.Index) == indexBefore &&
        !LocalizationJob.HasSession(legacy.Game, legacy.Reports), "Legacy session failed to restore cleanly");
    Require(LocalizationJob.Run(legacy.Game, legacy.Reports, _ => { }, afterUpdater: true,
        sessionMode: true) == null, "A superseded release was reapplied");
    Console.WriteLine("Passed: partial launch plans rejected. Legacy session restored and invalidated.");

    var latePatch = CreateFixture(root, "new-file-during-preflight");
    LocalizationJob.Run(latePatch.Game, latePatch.Reports, _ => { }, _ => Mask,
        () => File.OpenRead(latePatch.Memory), prepareOnly: true, sessionMode: true);
    string beforePatch = GameSession.ObserveResources(latePatch.Game);
    bool patchedDuringCheck = false;
    var lateResult = LocalizationJob.Run(latePatch.Game, latePatch.Reports, _ =>
    {
        File.WriteAllText(Path.Combine(latePatch.Game, "DNFM_Data", "StreamingAssets", "patch_list.bytes"), "official update");
        patchedDuringCheck = true;
    }, beforeGame: true, sessionMode: true, launchSnapshot: beforePatch);
    Require(patchedDuringCheck && lateResult == null && !LocalizationJob.HasSession(latePatch.Game, latePatch.Reports) &&
        Fingerprint(latePatch.Group) == before && Fingerprint(latePatch.Index) == indexBefore,
        "A patch starting during validation must stop the launch before writing the first file");
    GameSession.ObserveResources(root);

    var hotfix = CreateFixture(root, "updater-modified-during-launch");
    void PrepareHotfix() => LocalizationJob.Run(hotfix.Game, hotfix.Reports, _ => { }, _ => Mask,
        () => File.OpenRead(hotfix.Memory), prepareOnly: true, sessionMode: true);
    PrepareHotfix();
    string newIndex = null;
    Expect<IOException>(() => LocalizationJob.Run(hotfix.Game, hotfix.Reports, _ =>
    {
        File.AppendAllText(hotfix.Index, "official hotfix between validation and replacement");
        newIndex = Fingerprint(hotfix.Index);
    }, afterUpdater: true, sessionMode: true));
    Require(newIndex != null && Fingerprint(hotfix.Index) == newIndex && Fingerprint(hotfix.Group) == before &&
        !LocalizationJob.HasSession(hotfix.Game, hotfix.Reports),
        "A late official write was overwritten or rollback did not preserve new files");

    var stopped = CreateFixture(root, "stop-during-session");
    LocalizationJob.Run(stopped.Game, stopped.Reports, _ => { }, _ => Mask, () => File.OpenRead(stopped.Memory),
        prepareOnly: true, sessionMode: true);
    LocalizationJob.Run(stopped.Game, stopped.Reports, _ => { }, afterUpdater: true, sessionMode: true);
    Require(LocalizationJob.RestoreSession(stopped.Game, stopped.Reports, rearm: false) == LocalizationJob.RestoreResult.Restored &&
        Fingerprint(stopped.Group) == before && Fingerprint(stopped.Index) == indexBefore &&
        !LocalizationJob.HasSession(stopped.Game, stopped.Reports) &&
        !Directory.EnumerateFiles(Path.GetDirectoryName(stopped.Group)!, ".dnfm-*.tmp").Any() &&
        LocalizationJob.Run(stopped.Game, stopped.Reports, _ => { }, afterUpdater: true, sessionMode: true) == null,
        "Stopping must restore but not rearm the old session");
    var mixedSession = CreateFixture(root, "mixed-updater-repair");
    LocalizationJob.Run(mixedSession.Game, mixedSession.Reports, _ => { }, _ => Mask, () => File.OpenRead(mixedSession.Memory),
        prepareOnly: true, sessionMode: true);
    LocalizationJob.Run(mixedSession.Game, mixedSession.Reports, _ => { }, afterUpdater: true, sessionMode: true);
    File.WriteAllBytes(mixedSession.Index, originalIndex);
    Require(LocalizationJob.RestoreSession(mixedSession.Game, mixedSession.Reports) == LocalizationJob.RestoreResult.Changed &&
        Fingerprint(mixedSession.Group) == before && Fingerprint(mixedSession.Index) == indexBefore &&
        !LocalizationJob.HasSession(mixedSession.Game, mixedSession.Reports), "A partially restored session was rearmed");
    using (var cancel = new CancellationTokenSource())
    {
        var cancelled = CreateFixture(root, "cancel-preparation");
        Expect<OperationCanceledException>(() => LocalizationJob.Run(cancelled.Game, cancelled.Reports,
            progress => { if (progress.Contains("临时副本")) cancel.Cancel(); }, _ => Mask,
            () => File.OpenRead(cancelled.Memory), prepareOnly: true, sessionMode: true, cancellation: cancel.Token));
        Require(!LocalizationJob.HasSession(cancelled.Game, cancelled.Reports) &&
            !File.Exists(Path.Combine(cancelled.Game, "DNFM_Data", ".dnfm-prepared", "plan.json")) &&
            Fingerprint(cancelled.Group) == before && Fingerprint(cancelled.Index) == indexBefore,
            "Cancelled preparation published a plan or modified live files");
    }
    Console.WriteLine("Passed: late updater writes, manual stop, partial restore, cancelled preparation.");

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
    Require(originals.Length == 0 && !Directory.EnumerateDirectories(Path.GetDirectoryName(planPath)!).Any(),
        "Preparation must not duplicate the installed originals or stage a second translation");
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
    string occupied = Path.ChangeExtension(StagedScripts().First(), ".original.tmp");
    File.WriteAllText(occupied, "unexpected file");
    ApplySession();
    Require(!LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
        Fingerprint(session.Index) == indexBefore && File.ReadAllText(occupied) == "unexpected file",
        "An occupied backup destination must reject the whole batch without replacing it");
    File.Delete(occupied);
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
    string[] livePair = [session.Group, session.Index];
    var liveIds = livePair.Select(FileIdentity).ToArray();
    string[] translated = livePair.Select(live => StagedScripts().Single(path =>
        path.EndsWith("-" + Path.GetFileName(live) + ".tmp", StringComparison.Ordinal))).ToArray();
    var translatedIds = translated.Select(FileIdentity).ToArray();
    var translatedDigests = translated.Select(Fingerprint).ToArray();
    var parked = translated.Select(path => Path.ChangeExtension(path, ".original.tmp")).ToArray();
    var launch = await LocalizationWorker.RunAsync(new(session.Game, session.Reports, AfterUpdater: true, Prepared: sessionBuild));
    Require(launch.Outcome?.Summary.ChangedRows == 1 && launch.Prepared == sessionBuild && StagedScripts().Length == 0 &&
        RestoreScripts().Length == 2,
        "A successful launch should consume its staged files and keep the prepared build");
    Require(LocalizationJob.HasSession(session.Game, session.Reports) && File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup),
        "Session start did not apply the patch and retain a backup record");
    for (int round = 0; round < 5; round++)
    {
        if (round > 0) ApplySession();
        Require(LocalizationJob.HasSession(session.Game, session.Reports) && StagedScripts().Length == 0 &&
            livePair.Select(FileIdentity).SequenceEqual(translatedIds) && parked.Select(FileIdentity).SequenceEqual(liveIds) &&
            livePair.Select(Fingerprint).SequenceEqual(translatedDigests), "Launch copied or lost a resource");
        Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Restored &&
            !LocalizationJob.HasSession(session.Game, session.Reports) && Fingerprint(session.Group) == before &&
            Fingerprint(session.Index) == indexBefore && livePair.Select(FileIdentity).SequenceEqual(liveIds) &&
            translated.Select(FileIdentity).SequenceEqual(translatedIds) && translated.Select(Fingerprint).SequenceEqual(translatedDigests) &&
            StagedScripts().Length == 2 && RestoreScripts().Length == 0 && File.GetLastWriteTimeUtc(session.Group) == groupTime,
            "The same two files must trade names on each launch and exit, without growing the Temp set");
    }
    reused = false;
    LocalizationJob.Run(session.Game, session.Reports, status => reused |= status.Contains("复用"),
        _ => throw new Exception("Reversible session discarded the cache"), () => File.OpenRead(session.Memory),
        prepareOnly: true, sessionMode: true);
    Require(reused, "A completed exchange left stale manifest stamps");
    foreach (bool missing in new[] { false, true })
    {
        ApplySession();
        if (missing) File.Delete(parked[0]);
        else File.AppendAllText(parked[0], "corrupt");
        Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Restored &&
            Fingerprint(session.Group) == before && Fingerprint(session.Index) == indexBefore &&
            FileIdentity(session.Index) == liveIds[1] && translated.Select(FileIdentity).SequenceEqual(translatedIds) &&
            RestoreScripts().Length == 0, "Backup repair must replace only the damaged or missing original");
    }
    ApplySession();
    using (File.Open(session.Index, FileMode.Open, FileAccess.Read, FileShare.Read))
        Expect<IOException>(() => LocalizationJob.RestoreSession(session.Game, session.Reports));
    Require(LocalizationJob.HasSession(session.Game, session.Reports) && File.ReadAllBytes(session.Group).SequenceEqual(updatedGroup),
        "Failed restore did not roll back or retain its recovery record");
    Require(LocalizationJob.RestoreSession(session.Game, session.Reports) == LocalizationJob.RestoreResult.Restored &&
        Fingerprint(session.Group) == before && Fingerprint(session.Index) == indexBefore, "Restore retry failed");
    Console.WriteLine("Passed: reusable file identities across five exchanges, missing or corrupt original, locked restore and retry.");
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
    string updatedAssets = Environment.GetEnvironmentVariable("DNFM_TEST_UPDATED_RESOURCES");
    string expectedAssetHash = string.IsNullOrEmpty(updatedAssets) ? null : CheckUpdatedAsset(updatedAssets, assembly);
    static string CheckUpdatedAsset(string updatedAssets, Assembly assembly)
    {
        using var pack = assembly.GetManifestResourceStream("BundledUiPack");
        using var zip = new ZipArchive(pack);
        using var payload = zip.GetEntry("resources.assets").Open();
        using var bytes = new MemoryStream();
        payload.CopyTo(bytes);
        byte[] template = bytes.ToArray(), original = File.ReadAllBytes(updatedAssets);
        var rebuiltAsset = UnityTextResources.Build(original, template);
        Require(rebuiltAsset.AsSpan().IndexOf("998>{0}天\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("999>{0}小时\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("1061>{0}天 {1}小时 {2}分\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("6652>[{0}] 套装效果\r\n"u8) >= 0,
            "Moved resources lost time units or equipment names");
        Require(rebuiltAsset.AsSpan().IndexOf("557>冰属性强化\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("660>火属性强化\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("664>光属性强化\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("1159>冰属性强化 {0}\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("1160>暗属性强化 {0}\r\n"u8) >= 0 &&
            rebuiltAsset.AsSpan().IndexOf("1161>光属性强化 {0}\r\n"u8) >= 0,
            "Enchantment card and equipped stat labels must both be localized");
        Expect<InvalidDataException>(() => UnityTextResources.Build([.. original, 0], template));
        Expect<InvalidDataException>(() => UnityTextResources.Build(original[..40], template));
        byte[] unknown = (byte[])original.Clone();
        int start = unknown.AsSpan().IndexOf("Pretendard-Medium\0\0\0"u8);
        Require(start > 0, "No font in fixture");
        unknown[start + 100] ^= 1;
        Expect<InvalidDataException>(() => UnityTextResources.Build(unknown, template));
        byte[] changed = (byte[])original.Clone();
        int line = changed.AsSpan().IndexOf("998>{0}일"u8);
        "998>{0}월"u8.CopyTo(changed.AsSpan(line));
        Require(UnityTextResources.Build(changed, template).AsSpan().IndexOf("998>{0}월"u8) >= 0,
            "Updated time text was replaced by a stale translation");
        Console.WriteLine("Passed: relocated font, time units, stale source, corrupt font and invalid header.");
        return Convert.ToHexString(SHA256.HashData(rebuiltAsset));
    }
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
        string updatedBundles = Environment.GetEnvironmentVariable("DNFM_TEST_UPDATED_BUNDLES");
        string testBundles = Path.Combine(copy, "DNFM_Data", "StreamingAssets", "bundles");
        if (!string.IsNullOrEmpty(updatedBundles))
        {
            var scenes = CreateFixture(root, "complete-scenes");
            const string name = "ui_scene_perioditemlistpopupui.npk";
            string sceneDir = Path.Combine(scenes.Game, "DNFM_Data", "StreamingAssets", "bundles");
            Directory.CreateDirectory(sceneDir);
            string live = Path.Combine(sceneDir, name);
            File.Copy(Path.Combine(updatedBundles, name), live);
            string original = Fingerprint(live);
            var complete = LocalizationJob.Run(scenes.Game, scenes.Reports, _ => { }, _ => Mask,
                () => File.OpenRead(scenes.Memory), prepareOnly: true, sessionMode: true);
            Require(complete?.Summary.ChangedRows > 0 && Fingerprint(live) == original, "A scene-only batch must finish in one pass");
            LocalizationJob.Run(scenes.Game, scenes.Reports, _ => { }, afterUpdater: true, sessionMode: true);
            Require(Fingerprint(live) != original &&
                LocalizationJob.RestoreSession(scenes.Game, scenes.Reports) == LocalizationJob.RestoreResult.Restored &&
                Fingerprint(live) == original, "Completed cache promotion lost a staged scene");
            Console.WriteLine("Passed: finished scene cache promoted, applied and restored.");
        }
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
        else if (!string.IsNullOrEmpty(updatedAssets))
        {
            string asset = Path.Combine(copy, "DNFM_Data", "resources.assets");
            File.Copy(updatedAssets, asset);
            knownUi.Add((asset, Fingerprint(asset), expectedAssetHash));
            if (!string.IsNullOrEmpty(updatedBundles))
            {
                Directory.CreateDirectory(testBundles);
                foreach (var file in Directory.EnumerateFiles(updatedBundles, "*.npk"))
                    File.Copy(file, Path.Combine(testBundles, Path.GetFileName(file)));
            }
        }
        LocalizationJob.Run(copy, reports, Console.WriteLine, prepareOnly: true, sessionMode: true);
        if (!string.IsNullOrEmpty(updatedBundles))
        {
            using var plan = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(copy, "DNFM_Data", ".dnfm-prepared", "plan.json")));
            foreach (var file in plan.RootElement.GetProperty("files").EnumerateArray())
            {
                string name = file.GetProperty("name").GetString();
                if (!name.EndsWith(".npk")) continue;
                knownUi.Add((Path.Combine(testBundles, name), file.GetProperty("original").GetString(),
                    file.GetProperty("patched").GetString()));
            }
            foreach (string name in new[] { "ui_scene_towncustomhudbuttonui.npk", "ui_scene_townhudbuttonui.npk",
                        "ui_scene_perioditemlistpopupui.npk", "ui_scene_unionperioditemlistpopupui.npk",
                        "ui_scene_townhudinfoui.npk", "ui_scene_characterselectui.npk",
                        "ui_scene_invitefriendpopupui.npk", "ui_scene_invitefriendrequestpopupui.npk",
                        "ui_scene_superpowereventvotepopupui.npk", "ui_scene_trueorfalseeventquizhistorypopup.npk",
                        "ui_scene_trueorfalseeventselectfalsepopup.npk",
                        "ui_atlas_contents_invitefriendevent.npk", "ui_atlas_contents_event_newcharacterreserve05.npk",
                        "ui_atlas_contents_event_superpowerevent.npk", "ui_atlas_contents_event_trueorfalse.npk",
                        "ui_atlas_common.npk", "ui_atlas_contents_event_aradadvacademywinter.npk",
                        "ui_atlas_contents_event_invitefriendevent.npk", "ui_atlas_contents_event.npk",
                        "ui_atlas_contents_event_christmastreepleases2event.npk", "ui_atlas_contents_gearbuffevent.npk",
                        "ui_atlas_contents_event_growthsupportevent3.npk", "ui_atlas_contents_event_mileageshopevent.npk",
                        "ui_atlas_contents_temporaryevent.npk", "ui_scene_eventwindow_uisublayer.npk" })
                Require(knownUi.Any(item => Path.GetFileName(item.Target) == name), $"Missing scene: {name}");
        }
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
            if (!string.IsNullOrEmpty(updatedAssets))
            {
                var skillText = ReadTownHud(copy, 3581813010790274758UL);
                var mastery = skillText["mp3_BigWeaponMastery_explain"];
                Require(mastery.Contains("[通用]") && mastery.Contains("[装备念珠时]") &&
                    mastery.Contains("[装备战斧时]") && mastery.Contains("物理、魔法攻击力增加率") &&
                    mastery.Split("<float1>").Length == 6 && mastery.Split("%%").Length == 6 &&
                    skillText["mp3_BigWeaponMastery_flavorTxt"].Contains("念珠和战斧") &&
                    skillText["mp3_ChargeWeapon_explain"].Contains("<skilllink=905>疾风打</skilllink>") &&
                    skillText["mp3_TheBest7Hit_Ex_name"] == skillText["mp3_TheBest7Hit_name"] + "强化",
                    "The Exorcist skill descriptions or dynamic stats were not installed correctly");
                foreach (var (key, value) in skillText)
                    Require(!value.Any(c => c is >= '가' and <= '힣'), $"Korean remains in skill entry {key}");
                Console.WriteLine($"Verified {skillText.Count} localized skill rows, including section titles.");
                var npc = ReadTownHud(copy, 15704552023686038422UL);
                Require(labels["UI_HUD_BUTTON_TITLE_FSD"] == @"勇士\n之魂" && labels["kQuickMenu_23"] == "退出游戏" &&
                    labels["TIME_HOURS"] == "{0}小时" && labels["TIME_DAYS"] == "{0}天" &&
                    npc["field_name_Mannequin_package"] == "瓦尔哈拉" && npc["field_name_4115"] == "邮箱",
                    "Incorrect town, menu or logout text on the updated client");
                using var pending = JsonDocument.Parse(File.ReadAllBytes(bundled.Report));
                Require(!pending.RootElement.EnumerateArray().Any(item =>
                    item.GetProperty("resourceId").GetString() is "17095413980721061292" or "15704552023686038422"),
                    "Updated UI and town tables still have unmatched source rows");
                int turns = 0, blocks = 0;
                foreach (var group in pending.RootElement.EnumerateArray().GroupBy(item =>
                    item.GetProperty("resourceId").GetString()))
                {
                    if (group.Key is not ("7429889402240009438" or "10486331163723162076")) continue;
                    var dialogue = ReadTownHud(copy, ulong.Parse(group.Key));
                    foreach (var item in group)
                    {
                        string source = item.GetProperty("source").GetString();
                        string target = dialogue[item.GetProperty("key").GetString()];
                        if (source == target) continue;
                        var from = source.Split(@"\n");
                        var to = target.Split(@"\n");
                        Require(from.Length == to.Length, "Dialogue boundaries changed");
                        blocks++;
                        for (int i = 0; i < from.Length; i++)
                        {
                            if (from[i] == to[i]) continue;
                            static IEnumerable<string> Markers(string line) =>
                                System.Text.RegularExpressions.Regex.Matches(line, @"<[^<>]+>|\{[^{}]+\}|[0-9]+")
                                    .Select(m => m.Value);
                            Require(Markers(from[i]).SequenceEqual(Markers(to[i])) &&
                                !to[i].Any(c => c is >= '가' and <= '힣'), "Partial or unsafe speaker turn");
                            turns++;
                        }
                    }
                }
                Console.WriteLine($"Verified {turns} reused dialogue turns in {blocks} partially translated blocks.");
            }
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

static void CheckAppearanceRefresh(Assembly assembly)
{
    // Isolate WinForms' synchronization context from the async guard tests.
    Exception error = null;
    var thread = new Thread(() =>
    {
        try
        {
            using (var window = new MainForm())
            {
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var tray = (System.Windows.Forms.NotifyIcon)typeof(MainForm).GetField("tray", flags).GetValue(window);
                if (!tray.Visible) throw new Exception("Tray missing at startup");
                typeof(MainForm).GetMethod("UpdateButtons", flags).Invoke(window, null);
                if (!tray.Visible) throw new Exception("Idle refresh hid tray");
                tray.ContextMenuStrip.Items.Cast<System.Windows.Forms.ToolStripItem>().Single(i => i.Text == "退出程序").PerformClick();
                if (!window.IsDisposed) throw new Exception("Tray exit did not close idle window");
            }
            using var stream = assembly.GetManifestResourceStream("AssistantIcon");
            using var icon = new System.Drawing.Icon(stream);
            using var view = new AssistantView(icon);
            view.ShowState(new(true, false, @"D:\DNFM", false, false, true, true,
                "汉化完成。现在可以正常启动游戏。", StatusTone.Success));

            int Refresh(int dpi, int percent, bool dark = false, bool contrast = false)
            {
                view.SetAppearance(AssistantTheme.For(dark, contrast), dpi, percent, motion: false);
                int width = view.IdealWidth;
                int height = view.Measure(width, arrange: true);
                view.Size = new System.Drawing.Size(width, height);
                foreach (System.Windows.Forms.Control child in view.Controls)
                    Require(child.Font.Height > 0, "A control kept a disposed font");
                using var image = new System.Drawing.Bitmap(width, height);
                view.DrawToBitmap(image, view.ClientRectangle);
                return height;
            }

            int baseline = Refresh(96, 100);
            Require(Refresh(96, 100) == baseline && Refresh(96, 100, dark: true) == baseline,
                "Settings and theme notifications changed the layout at the same scale");
            // Rounding changes the title but leaves some button fonts unchanged.
            Refresh(96, 103, contrast: true);
            Require(Refresh(144, 125) > baseline && Refresh(96, 100) == baseline,
                "A DPI and text scale round trip invalidated the view");
        }
        catch (Exception ex) { error = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (error != null) throw new InvalidOperationException("Appearance refresh failed", error);
    Console.WriteLine("Passed: idle settings refresh, theme, DPI and partial font changes.");
}

static string FileIdentity(string file)
{
    // FILE_ID_INFO includes the volume serial and NTFS file ID. A same-content
    // copy would have a different ID even if all timestamps were preserved.
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        int infoClass, [System.Runtime.InteropServices.Out] byte[] data, uint length);
    using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    byte[] info = new byte[24];
    if (!GetFileInformationByHandleEx(handle, 18, info, (uint)info.Length))
        throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    return Convert.ToHexString(info);
}

static Dictionary<string, string> ReadTownHud(string game, ulong hudTableId = 17095413980721061292UL)
{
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
