using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;
const string TestedExe = "7FBD5763A3E550B9C6CDB3B37DE62455411B7626D971F7368712384CCBDC5250";
const string TestedGroup = "D17DE83B0C9B2ACC00DAC7BECFE26487B9D65267FE72FF461731DA53245AC237";
const string TestedIndex = "905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F";
bool checkOnly = args.Length > 0 && args[0] == "--check";
string[] paths = checkOnly ? args[1..] : args;
try
{
    if (paths.Length > 1 || paths.Any(path => path.StartsWith("--", StringComparison.Ordinal)))
        throw new ArgumentException("用法：DnfmLocalization.LaunchTest.exe [--check] [游戏目录]");
    if (!LocalizationJob.HasBundledMemory)
        throw new InvalidDataException("测试程序没有打包新版译文库。");
    string game = Path.GetFullPath(paths.Length == 1 ? paths[0] : ReadGameRoot());
    string exe = Path.Combine(game, "DNFM.exe");
    string scripts = Path.Combine(game, "DNFM_Data", "StreamingAssets", "script");
    string group = Path.Combine(scripts, WindowsLocalizationPack.GroupName);
    string index = Path.Combine(scripts, WindowsLocalizationPack.IndexName);
    foreach (string file in new[] { exe, group, index })
        if (!File.Exists(file)) throw new FileNotFoundException("未找到需要的游戏文件，请确认游戏目录。", file);
    if (Hash(exe) != TestedExe) throw new InvalidDataException("游戏版本与本次测试不匹配，未修改文件。");
    Console.WriteLine($"游戏目录：{game}");

    if (checkOnly)
    {
        Console.WriteLine(IsOriginalPair() ? "启动测试预检通过；当前为原版文字资源。" :
            "启动测试预检通过；当前不是原版文字资源，需等官方更新器正常恢复。" );
        return 0;
    }

    if (Running("DNFM")) throw new IOException("请先退出游戏，再运行本脚本。");
    Console.WriteLine("已就绪。现在从官方启动器正常启动游戏。按 Ctrl+C 可取消。");
    var wait = Stopwatch.StartNew();
    bool sawUpdater = false;
    while (wait.Elapsed < TimeSpan.FromMinutes(5))
    {
        if (Running("DNFM"))
            throw new IOException("游戏已启动，没等到可安全写入的窗口，本次未写入汉化。");
        bool updaterRunning = Running("NGM64");
        if (updaterRunning && !sawUpdater)
        {
            sawUpdater = true;
            Console.WriteLine("检测到更新器，等待它退出…");
        }
        else if (sawUpdater && !updaterRunning)
            break;
        Thread.Sleep(100);
    }
    if (wait.Elapsed >= TimeSpan.FromMinutes(5))
        throw new TimeoutException("等待更新器超时，本次未写入汉化。");

    if (Running("DNFM") || Running("NGM64"))
        throw new IOException("游戏或更新器已在运行，本次未写入汉化。");
    if (Hash(exe) != TestedExe || !IsOriginalPair())
        throw new InvalidDataException("更新后资源与本次测试版本不匹配，本次未写入汉化。");
    var outcome = LocalizationJob.Run(game, Path.Combine(LocalizationJob.AppData, "reports"), Console.WriteLine);
    if (outcome.Summary.ChangedRows == 0)
        throw new InvalidDataException("这个版本没有可应用的译文，本次未写入汉化。");
    Console.WriteLine($"新版文字汉化已写入且校验通过（{outcome.Summary.ChangedRows:N0} 条）。请在游戏内确认显示效果。");
    return 0;

    bool IsOriginalPair() => Hash(group) == TestedGroup && Hash(index) == TestedIndex;
}
catch (Exception failure)
{
    Console.Error.WriteLine($"测试未完成：{failure.Message}");
    return 1;
}

static string ReadGameRoot()
{
    string preferences = Path.Combine(LocalizationJob.AppData, "desktop-preferences.json");
    if (File.Exists(preferences))
    {
        using var json = JsonDocument.Parse(File.ReadAllText(preferences));
        if (json.RootElement.TryGetProperty("gameRoot", out var value) && value.GetString() is { } configured &&
            Path.IsPathFullyQualified(configured) && File.Exists(Path.Combine(configured, "DNFM.exe")))
            return configured;
    }
    return @"D:\DNFM\DNFM";
}

static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}

static bool Running(string name)
{
    var processes = Process.GetProcessesByName(name);
    foreach (var process in processes) process.Dispose();
    return processes.Length > 0;
}
