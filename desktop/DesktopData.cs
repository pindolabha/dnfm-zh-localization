using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal static partial class LocalizationJob
{
    // These resources stay in the mapped EXE until an actual cache miss.
    private const string MemoryFile = "translation-memory.json";
    private static readonly string[] ModelFiles =
        ["config.json", "model.bin", "shared_vocabulary.json", "sentencepiece.bpe.model", "LICENSE", "README.md"];
    private static readonly string[] OcrFiles =
        ["ch_PP-OCRv5_det_mobile.onnx", "korean_PP-OCRv5_rec_mobile.onnx"];

    private static bool Embedded(string name) =>
        typeof(LocalizationJob).Assembly.GetManifestResourceInfo("Desktop." + name) != null;

    private static Stream OpenData(string name)
    {
        var stream = typeof(LocalizationJob).Assembly.GetManifestResourceStream("Desktop." + name)
            ?? throw new InvalidDataException($"程序缺少内置文件 {name}，请重新下载完整程序。");
        return new BrotliStream(stream, CompressionMode.Decompress);
    }

    // Preserve the seekable input required by the table-at-a-time text reader.
    // A nonseekable decoder would load the entire JSON object graph into RAM.
    private static Stream OpenBundledMemory()
    {
        if (!Embedded(MemoryFile))
            return typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledTranslationMemory")
                ?? throw new InvalidDataException("此程序没有内置译文库，请使用完整的桌面发布版。");
        using var input = OpenData(MemoryFile);
        var file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            input.CopyTo(file);
            file.Position = 0;
            if (Convert.ToHexString(SHA256.HashData(file)) != ResourceHash("BundledTranslationMemory"))
                throw new InvalidDataException("内置译文库校验失败，请重新下载程序。");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static string ExpandFiles(string folder, string[] names, CancellationToken cancellation, Action<string> progress = null)
    {
        Directory.CreateDirectory(folder);
        RequireRegular(folder, FileAttributes.Directory);
        foreach (string name in names)
        {
            cancellation.ThrowIfCancellationRequested();
            using var input = IsLight && !Embedded(name)
                ? OpenModel(name, progress, cancellation) : OpenData(name);
            using var output = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyToAsync(output, 131072, cancellation).GetAwaiter().GetResult();
        }
        return folder;
    }

    internal static string HelpText(bool notices)
    {
        static string Read(string name)
        {
            using var reader = new StreamReader(OpenData(name), Encoding.UTF8);
            return reader.ReadToEnd();
        }
        return notices ? string.Join("\n\n", Read("LICENSE"), Read("README.md"), Read("IMAGE-NOTICES.txt"))
                       : Read("使用说明.txt");
    }

    // Explicit maintenance operation for the publisher. Normal startup never
    // creates a build directory or needs the source checkout.
    internal static void ExportBuildInputs(string destination)
    {
        string root = Path.GetFullPath(destination);
        if (Path.Exists(root)) throw new IOException("请指定尚不存在的构建资料目录。");
        Directory.CreateDirectory(root);
        RequireRegular(root, FileAttributes.Directory);
        using (var source = OpenBundledMemory())
        using (var target = File.Open(Path.Combine(root, MemoryFile), FileMode.CreateNew, FileAccess.Write))
            source.CopyTo(target);
        using (var source = typeof(LocalizationJob).Assembly.GetManifestResourceStream("BundledUiPack")
            ?? throw new InvalidDataException("缺少内置界面包。"))
        using (var target = File.Open(Path.Combine(root, "windows-localization-ui-labels.zip"), FileMode.CreateNew, FileAccess.Write))
            source.CopyTo(target);
        string models = ExpandFiles(Path.Combine(root, "models"), OcrFiles, default);
        ExpandFiles(Path.Combine(models, "translation-model"), ModelFiles, default);
        _ = HelpText(false);
        _ = HelpText(true);
    }
}
