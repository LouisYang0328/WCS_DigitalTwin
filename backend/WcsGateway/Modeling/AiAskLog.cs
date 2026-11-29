using System.Globalization;
using System.Text;

namespace WcsGateway.Modeling;

/// <summary>一条对话日志：既是写入 txt 的内容，也是从 txt 解析回来的记录。</summary>
public sealed record AiAskLogEntry(
    string Time, string SceneId, string Source, string Model, string Question,
    string Answer, long LatencyMs, string Actor, string Summary);

/// <summary>今日日志的最新一条对话。File 为 null 表示今天的日志文件还不存在。</summary>
public sealed record AiAskLogSnapshot(string Directory, string? File, AiAskLogEntry? Entry);

/// <summary>一次日志写入的结果。File 为空串表示两处目录都写不进去（问答本身不受影响）。</summary>
public sealed record AiAskLogResult(string Directory, string File);

/// <summary>文件夹选择弹层用的一层目录清单：只返回子文件夹名，不返回任何文件。</summary>
public sealed record AiLogDirectoryListing(string Path, string? Parent, IReadOnlyList<string> Directories, string? Error);

/// <summary>
/// 项目问答对话日志：纯文本 txt，按天分文件（ask-yyyy-MM-dd.txt）。
/// 跨天后自动切到新文件，旧文件保持原样不再追加，即"每天截断一次"。
/// 默认落在 data/projects/{code}/log/，可在前端改为网关所在机器的任意可写文件夹。
/// 写日志失败绝不影响问答：自定义目录不可写时回退默认目录，再失败只记告警。
/// 文件格式（每条以分隔线开头，固定四行头 + 多行答案，便于只读文件尾部取最后一条）：
///   ━━━━…
///   [时间] 场景=x | 来源=model|offline|error | 模型=x | 耗时=123ms | 用户=x
///   依据：…
///   问：…
///   答：…（可多行，直到下一条分隔线）
/// </summary>
public sealed class AiAskLogStore(AiProjectConfigStore config, ILogger<AiAskLogStore> logger)
{
    private const string Separator = "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━";
    private const int TailBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string FileName(DateTime day) => $"ask-{day:yyyy-MM-dd}.txt";

    /// <summary>生效目录：配置了自定义目录就用它，否则用项目目录下的 log；配置损坏时回退默认目录而不是让问答失败。</summary>
    public async Task<string> ResolveDirectoryAsync(string project, CancellationToken cancellationToken = default)
    {
        string? configured = null;
        try { configured = (await config.GetAsync(project, cancellationToken))?.LogDirectory; }
        catch (ArgumentException) { /* 配置文件损坏：按默认目录记录 */ }
        return ResolveDirectory(project, configured);
    }

    public string ResolveDirectory(string project, string? configuredDirectory)
    {
        try
        {
            var custom = AiProjectConfigStore.NormalizeLogDirectory(configuredDirectory);
            return custom.Length > 0 ? custom : config.DefaultLogDirectory(project);
        }
        catch (ArgumentException) { return config.DefaultLogDirectory(project); }
    }

    /// <summary>目录是否可写：创建目录并写一个探针文件再删除。保存配置前调用，失败抛 ArgumentException。</summary>
    public static void EnsureWritable(string directory)
    {
        var probe = Path.Combine(directory, $".wcs-log-probe-{Guid.NewGuid():N}");
        var reason = "无法创建或写入";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(probe, "ok", Utf8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException)
        {
            if (error is UnauthorizedAccessException) reason = "没有写入权限";
            throw new ArgumentException($"对话日志目录不可写（{reason}）：{directory}");
        }
        finally
        {
            try { File.Delete(probe); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>追加一条对话。请求取消时也必须把这条记录写完，所以这里不使用请求的 CancellationToken。</summary>
    public async Task<AiAskLogResult> AppendAsync(string project, string? configuredDirectory, AiAskLogEntry entry)
    {
        var now = DateTime.Now;
        var primary = ResolveDirectory(project, configuredDirectory);
        var fallback = config.DefaultLogDirectory(project);
        var isCustom = !string.Equals(primary, fallback, StringComparison.OrdinalIgnoreCase);
        await Gate.WaitAsync();
        try
        {
            try { return new AiAskLogResult(primary, await WriteAsync(primary, now, entry)); }
            catch (Exception error) when (IsStorageFailure(error))
            {
                if (!isCustom)
                {
                    logger.LogWarning("项目 {Project} 的对话日志写入失败，已跳过记录：{Message}", project, error.Message);
                    return new AiAskLogResult(primary, "");
                }
                logger.LogWarning("项目 {Project} 的自定义对话日志目录 {Directory} 不可写，回退默认目录：{Message}",
                    project, primary, error.Message);
            }
            try { return new AiAskLogResult(fallback, await WriteAsync(fallback, now, entry)); }
            catch (Exception error) when (IsStorageFailure(error))
            {
                logger.LogWarning("项目 {Project} 的对话日志回退默认目录后仍写入失败，已跳过记录：{Message}", project, error.Message);
                return new AiAskLogResult(fallback, "");
            }
        }
        finally { Gate.Release(); }
    }

    private static bool IsStorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static async Task<string> WriteAsync(string directory, DateTime now, AiAskLogEntry entry)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName(now));
        var text = new StringBuilder();
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            text.Append("WCS 数字孪生 · 项目问答对话日志").Append('\n')
                .Append($"日期：{now:yyyy-MM-dd}（每天一个文件，跨天自动切换，旧文件不再改动）").Append('\n');
        }
        text.Append(Separator).Append('\n')
            .Append('[').Append(entry.Time).Append("] 场景=").Append(entry.SceneId)
            .Append(" | 来源=").Append(entry.Source)
            .Append(" | 模型=").Append(entry.Model)
            .Append(" | 耗时=").Append(entry.LatencyMs.ToString(CultureInfo.InvariantCulture)).Append("ms")
            .Append(" | 用户=").Append(entry.Actor).Append('\n')
            .Append("依据：").Append(OneLine(entry.Summary)).Append('\n')
            .Append("问：").Append(OneLine(entry.Question)).Append('\n')
            .Append("答：").Append(NormalizeLines(entry.Answer).TrimEnd()).Append('\n');
        await File.AppendAllTextAsync(path, text.ToString(), Utf8);
        return path;
    }

    /// <summary>读取今日日志的最后一条。只读文件尾部，日志再大也不会把整文件读进内存。</summary>
    public async Task<AiAskLogSnapshot> ReadLatestAsync(string project, string? configuredDirectory, CancellationToken cancellationToken = default)
    {
        var directory = await ResolveDirectoryAsync(project, cancellationToken);
        var path = Path.Combine(directory, FileName(DateTime.Now));
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path)) return new AiAskLogSnapshot(directory, null, null);
            string text;
            try { text = await ReadTailAsync(path, cancellationToken); }
            catch (Exception error) when (IsStorageFailure(error))
            {
                return new AiAskLogSnapshot(directory, null, null);
            }
            var entry = ParseLatest(text);
            return new AiAskLogSnapshot(directory, entry is null ? null : Path.GetFileName(path), entry);
        }
        finally { Gate.Release(); }
    }

    private static async Task<string> ReadTailAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        if (stream.Length > TailBytes)
        {
            stream.Seek(-TailBytes, SeekOrigin.End);
            var tail = new byte[TailBytes];
            await stream.ReadExactlyAsync(tail, cancellationToken);
            // 起点可能落在多字节字符或半行上：丢弃第一行。
            var text = Utf8.GetString(tail);
            var newline = text.IndexOf('\n');
            return newline < 0 ? "" : text[(newline + 1)..];
        }
        var buffer = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        return Utf8.GetString(buffer).TrimStart('\uFEFF');
    }

    /// <summary>从日志文本解析最后一条；没有完整记录时返回 null。public 供回归直接断言。</summary>
    public static AiAskLogEntry? ParseLatest(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var normalized = text.Replace("\r\n", "\n");
        var index = normalized.LastIndexOf(Separator, StringComparison.Ordinal);
        if (index < 0) return null;
        // 分隔线后面紧跟换行：去掉它，保证 lines[0] 就是头部行。
        var lines = normalized[(index + Separator.Length)..].TrimStart('\n').Split('\n');
        if (lines.Length < 4) return null;
        var header = lines[0];
        var close = header.IndexOf(']');
        if (header.Length < 3 || header[0] != '[' || close < 0) return null;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in header[(close + 1)..].Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2) fields[pair[0].Trim()] = pair[1].Trim();
        }
        string Get(string key) => fields.GetValueOrDefault(key) ?? "";
        var latency = new string(Get("耗时").TakeWhile(char.IsDigit).ToArray());
        return new AiAskLogEntry(
            header[1..close], Get("场景"), Get("来源"), Get("模型"),
            Strip(lines[2], "问："),
            // 答案在最后且可多行：取到记录末尾，去掉「答：」前缀与末尾空行。
            Strip(string.Join("\n", lines.Skip(3)).TrimEnd(), "答："),
            long.TryParse(latency, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) ? ms : 0,
            Get("用户"),
            Strip(lines[1], "依据："));
    }

    private static string Strip(string line, string prefix) =>
        line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : line;

    private static string OneLine(string? value) => (value ?? "").Replace("\r", " ").Replace("\n", " ");

    private static string NormalizeLines(string value) => (value ?? "").Replace("\r\n", "\n");

    /// <summary>
    /// 文件夹选择弹层的数据源：path 为空时列出盘符（Windows）或根目录，否则列出该路径的子文件夹。
    /// 目标路径不存在时上溯到最近存在的上级目录。只列文件夹名，跳过链接点与隐藏目录，避免循环和无关目录。
    /// </summary>
    public static AiLogDirectoryListing ListDirectories(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (OperatingSystem.IsWindows())
                {
                    var roots = new List<string>();
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        try { if (drive.IsReady) roots.Add(drive.RootDirectory.FullName); }
                        catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    return new AiLogDirectoryListing("", null, roots, null);
                }
                return List("/", null);
            }

            var trimmed = path.Trim().Trim('"');
            var full = Path.GetFullPath(AiProjectConfigStore.TrimEndingSeparator(trimmed));
            while (!Directory.Exists(full))
            {
                var ancestor = Path.GetDirectoryName(AiProjectConfigStore.TrimEndingSeparator(full));
                if (string.IsNullOrEmpty(ancestor) || ancestor == full) break;
                full = ancestor;
            }
            return List(full, Path.GetDirectoryName(AiProjectConfigStore.TrimEndingSeparator(full)));
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            return new AiLogDirectoryListing("", null, [], "无法读取该路径：" + error.Message);
        }
    }

    private static AiLogDirectoryListing List(string full, string? parent)
    {
        var names = new List<string>();
        try
        {
            foreach (var candidate in Directory.EnumerateDirectories(full))
            {
                try
                {
                    var info = new DirectoryInfo(candidate);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (info.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                    names.Add(info.Name);
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
                if (names.Count >= 500) break;
            }
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            return new AiLogDirectoryListing(full, parent, [], "没有权限读取该文件夹：" + error.Message);
        }
        names.Sort(StringComparer.CurrentCultureIgnoreCase);
        return new AiLogDirectoryListing(full, parent, names, null);
    }
}
