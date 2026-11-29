using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WcsGateway.Configuration;

public sealed record CadFileEntry
{
    public string File { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public long Size { get; init; }
    public string UploadedBy { get; init; } = "";
    public DateTimeOffset UploadedAt { get; init; }
}

/// <summary>
/// 项目 CAD 图纸库:文件落盘 data/projects/{code}/cad/(与 PLC/集成配置同数据目录,
/// 不经静态文件暴露,内容经鉴权接口下发),元数据放同目录 index.json sidecar。
/// 物理文件名统一 ASCII 消毒,原始中文名只留在 displayName,避免 URL/跨平台编码问题。
/// </summary>
public sealed partial class CadFileStore
{
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public static readonly string[] AllowedExtensions = [".dwg", ".dxf", ".pdf", ".png", ".jpg", ".jpeg"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _dataRoot;
    private readonly object _gate = new();

    public CadFileStore(GatewayOptions options, string webRoot)
    {
        var connectionFile = GatewayServices.ResolvePath(options.ConfigFile, webRoot);
        _dataRoot = Path.GetDirectoryName(connectionFile)
            ?? throw new InvalidOperationException("连接配置目录无效。");
    }

    public IReadOnlyList<CadFileEntry> List(string project)
    {
        lock (_gate)
        {
            var entries = LoadIndex(DirectoryPath(project));
            // 索引与磁盘对账:索引为准,磁盘缺失的条目标注存在性由调用方自行判断;
            // 磁盘多出的散文件不列(未登记的上传视为无效)。
            return entries;
        }
    }

    public async Task<CadFileEntry> AddAsync(string project, string displayName, Stream content, string actor,
        CancellationToken cancellationToken = default)
    {
        var extension = Path.GetExtension(displayName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException($"不支持的图纸格式,允许:{string.Join(" / ", AllowedExtensions)}。");

        var directory = DirectoryPath(project);
        lock (_gate)
        {
            Directory.CreateDirectory(directory);
        }
        var physical = UniqueName(directory, SanitizeFileName(displayName));
        var path = Path.Combine(directory, physical);
        long size;
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                size = await CopyWithLimitAsync(content, output, cancellationToken);
            }
        }
        catch
        {
            // 超限/中断时清掉半成品,避免磁盘残留未登记文件。
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
        if (size == 0)
        {
            File.Delete(path);
            throw new ArgumentException("不能上传空文件。");
        }
        var entry = new CadFileEntry
        {
            File = physical,
            DisplayName = Path.GetFileName(displayName),
            Size = size,
            UploadedBy = actor,
            UploadedAt = DateTimeOffset.UtcNow
        };
        lock (_gate)
        {
            var entries = LoadIndex(directory).ToList();
            entries.Add(entry);
            SaveIndex(directory, entries);
        }
        return entry;
    }

    public bool Remove(string project, string file)
    {
        var directory = DirectoryPath(project);
        lock (_gate)
        {
            var entries = LoadIndex(directory).ToList();
            var entry = entries.FirstOrDefault(item => string.Equals(item.File, file, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            entries.Remove(entry);
            SaveIndex(directory, entries);
            var path = Path.Combine(directory, entry.File);
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
    }

    public string? ResolvePath(string project, string file)
    {
        var directory = DirectoryPath(project);
        lock (_gate)
        {
            var entry = LoadIndex(directory)
                .FirstOrDefault(item => string.Equals(item.File, file, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            var path = Path.Combine(directory, entry.File);
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>展示名转安全物理名:仅保留字母数字点线,其余折叠为 -;无有效字符时按扩展名兜底。</summary>
    public static string SanitizeFileName(string displayName)
    {
        var name = Path.GetFileName(displayName ?? "");
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var stem = Path.GetFileNameWithoutExtension(name);
        stem = UnsafeChars().Replace(stem, "-").Trim('-', '.');
        if (stem.Length > 60) stem = stem[..60].TrimEnd('-', '.');
        if (stem.Length == 0) stem = "drawing";
        return stem + extension;
    }

    private static string UniqueName(string directory, string desired)
    {
        if (!File.Exists(Path.Combine(directory, desired))) return desired;
        var stem = Path.GetFileNameWithoutExtension(desired);
        var extension = Path.GetExtension(desired);
        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var candidate = $"{stem}-{suffix}{extension}";
            if (!File.Exists(Path.Combine(directory, candidate))) return candidate;
        }
        throw new IOException("图纸目录内同名文件过多。");
    }

    private static async Task<long> CopyWithLimitAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxFileBytes)
                throw new ArgumentException($"图纸超过大小上限({MaxFileBytes / 1024 / 1024} MB)。");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        await output.FlushAsync(cancellationToken);
        return total;
    }

    private string DirectoryPath(string project) =>
        Path.Combine(_dataRoot, "projects", project, "cad");

    private static List<CadFileEntry> LoadIndex(string directory)
    {
        var path = Path.Combine(directory, "index.json");
        if (!File.Exists(path)) return [];
        var entries = JsonSerializer.Deserialize<List<CadFileEntry>>(File.ReadAllText(path), JsonOptions);
        return entries ?? [];
    }

    private static void SaveIndex(string directory, List<CadFileEntry> entries)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "index.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entries, JsonOptions), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex UnsafeChars();
}
