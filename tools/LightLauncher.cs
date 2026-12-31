// Compiled by Windows' .NET Framework C# compiler. The desktop runtime may not exist yet.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("DNFM 汉化助手")]
internal static class LightLauncher
{
    const string VersionTag = "10.0.16";
    const string CoreHash = "49d59abed15d08c1369a9b8b4441dc472ef95a915d38c0c1090d0b2d6b5fa9e430cf4e6a410629afeab54dac4b3b0d102ebcdc07ae3930f5954dcf8fe0c30858";
    const string DesktopHash = "081637c3a6da892d79d44b7590bbfb5d773788999b91b56dc3a944bc292f5c52a158861b3d71f685037702604aec89e48b2d938407d44b582eb80513de361a76";
#if TEST_PRIVATE
    static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-profile");
#else
    static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "DNFM-Localization");
#endif
    static readonly string Private = Path.Combine(Root, "runtime", VersionTag);
    static string Hash(string path, HashAlgorithm algorithm)
    {
        using (algorithm)
        using (var stream = File.OpenRead(path))
            return BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    static bool Installed(string root)
    {
        var desktop = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
        if (!Directory.Exists(desktop)) return false;
        foreach (var directory in Directory.GetDirectories(desktop, "10.0.*"))
        {
            string v = Path.GetFileName(directory);
            Version version;
            if (Version.TryParse(v, out version) && version >= new Version(VersionTag)
                && File.Exists(Path.Combine(directory, "System.Windows.Forms.dll"))
                && File.Exists(Path.Combine(root, "shared", "Microsoft.NETCore.App", v, "coreclr.dll"))
                && File.Exists(Path.Combine(root, "host", "fxr", v, "hostfxr.dll"))) return true;
        }
        return false;
    }

    static async Task Fetch(WebClient client, string kind, string name, string expected,
                            string stage, Label label, ProgressBar bar)
    {
        string file = Path.Combine(Root, expected + ".zip");
        if (!File.Exists(file) || Hash(file, SHA512.Create()) != expected)
        {
            label.Text = "首次启动，正在从微软下载 " + name + "…";
            bar.Value = 0;
            string url = "https://builds.dotnet.microsoft.com/dotnet/" + kind + "/" + VersionTag
                + "/" + name + "-" + VersionTag + "-win-x64.zip";
            string part = file + ".part";
            await client.DownloadFileTaskAsync(new Uri(url), part);
            if (Hash(part, SHA512.Create()) != expected) throw new InvalidDataException("微软运行库校验失败。");
            if (File.Exists(file)) File.Delete(file);
            File.Move(part, file);
        }
        label.Text = "正在解压运行库…";
        await Task.Run(() => ZipFile.ExtractToDirectory(file, stage));
    }

    static bool InstallRuntime()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        using (var client = new WebClient())
        using (var window = new Form { Text = "DNFM 汉化助手", Width = 435, Height = 125,
            MaximizeBox = false, StartPosition = FormStartPosition.CenterScreen })
        {
            var label = new Label { Left = 12, Top = 12, Width = 395 };
            var bar = new ProgressBar { Left = 12, Top = 40, Width = 390 };
            window.Controls.AddRange(new Control[] { label, bar });
            bool complete = false, busy = true;
            window.FormClosing += (s, e) => {
                if (busy) { e.Cancel = true; client.CancelAsync(); }
            };
            client.DownloadProgressChanged += (s, e) => bar.Value = Math.Max(0, Math.Min(e.ProgressPercentage, 100));
            window.Shown += async (s, e) => {
                string stage = Private + "." + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(stage);
                    await Fetch(client, "Runtime", "dotnet-runtime", CoreHash, stage, label, bar);
                    await Fetch(client, "WindowsDesktop", "windowsdesktop-runtime", DesktopHash, stage, label, bar);
                    if (!Installed(stage)) throw new InvalidDataException("运行库不完整。");
                    if (Directory.Exists(Private)) Directory.Move(Private, stage + ".old");
                    Directory.Move(stage, Private);
                    complete = true;
                    File.Delete(Path.Combine(Root, CoreHash + ".zip"));
                    File.Delete(Path.Combine(Root, DesktopHash + ".zip"));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { MessageBox.Show("运行库准备失败，请检查网络和磁盘空间后重试。\n" + ex.Message, window.Text); }
                finally
                {
                    busy = false;
                    window.Close();
                    try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch (IOException) { }
                }
            };
            Application.Run(window);
            return complete;
        }
    }

    static string Client()
    {
        var assembly = Assembly.GetExecutingAssembly();
        string id;
        using (var reader = new StreamReader(assembly.GetManifestResourceStream("digest")))
            id = reader.ReadToEnd().Trim().ToLowerInvariant();
        string folder = Path.Combine(Root, "client", id);
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "DnfmLocalization.exe");
        if (File.Exists(file) && Hash(file, SHA256.Create()) == id) return file;
        string temp = file + ".tmp";
        using (var stream = assembly.GetManifestResourceStream("client"))
        using (var target = File.Create(temp)) stream.CopyTo(target);
        if (Hash(temp, SHA256.Create()) != id) throw new InvalidDataException("汉化助手文件校验失败。");
        if (File.Exists(file)) File.Delete(file);
        File.Move(temp, file);
        return file;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            bool created;
            using (var gate = new System.Threading.Mutex(true, @"Local\DNFM-LightLauncher", out created))
            {
                if (!created) return 1;
                string runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
#if TEST_PRIVATE
                runtime = Private;
#endif
                if (!Installed(runtime))
                {
                    runtime = Private;
                    if (!Installed(runtime) && !InstallRuntime()) return 1;
                }
                var start = new ProcessStartInfo(Client()) { UseShellExecute = false };
                start.EnvironmentVariables["DOTNET_ROOT_X64"] = runtime;
                start.EnvironmentVariables["DOTNET_ROOT"] = runtime;
                start.EnvironmentVariables["DNFM_DISTRIBUTION"] = AppDomain.CurrentDomain.BaseDirectory;
                if (args.Length == 2 && args[0] == "--export-build-inputs")
                    start.Arguments = "--export-build-inputs \"" + Path.GetFullPath(args[1]).TrimEnd('\\') + "\"";
                using (var child = Process.Start(start))
                {
                    if (start.Arguments.Length == 0) return 0;
                    child.WaitForExit();
                    return child.ExitCode;
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "DNFM 汉化助手");
            return 1;
        }
    }
}
