using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace WcsGateway.Modeling;

/// <summary>
/// 前端 JS 补丁的确定性门禁。AI 只产出 find/replace 草稿，这里在生成与审批时各校验一次：
/// 目标文件白名单、基线哈希（并发保护）、片段唯一命中、危险代码黑名单、导出契约与大小上限。
/// 不做"边生成边执行"，也不改 web/src 源码。
/// </summary>
public static class JsPatchValidator
{
    public static readonly string[] AllowedFiles = ["layout.js", "mapping.js"];
    public const int MaxReplacements = 10;
    public const int MaxFindLength = 2000;
    public const int MaxReplaceLength = 4000;
    public const int MaxFileBytes = 512 * 1024;

    private static readonly string[] ForbiddenPatterns =
    [
        "fetch(", "XMLHttpRequest", "import(", "require(", "eval(", "new Function",
        "document.cookie", "localStorage", "sessionStorage", "window.location",
        "<script", "WebSocket(", "sendBeacon", "document.write"
    ];

    private static readonly Dictionary<string, string> RequiredExports = new(StringComparer.OrdinalIgnoreCase)
    {
        ["layout.js"] = "window.WCS_CONVEYOR_LAYOUT",
        ["mapping.js"] = "window.WCS_CONVEYOR_S7_MAPPING"
    };

    public sealed record Replacement(string Find, string Replace, string Reason);
    public sealed record ValidationResult(string Content, IReadOnlyList<Replacement> Replacements, string Sha256Before);

    public static ValidationResult Validate(JsonObject patch, string currentContent)
    {
        var target = patch["targetFile"]?.GetValue<string>() ?? "";
        if (!AllowedFiles.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("目标文件只能是 layout.js / mapping.js。");

        var before = Sha256(currentContent);
        var baseline = patch["baseSha256"]?.GetValue<string>() ?? "";
        if (!string.Equals(baseline, before, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("脚本基线已变化（或有并发修改），请重新生成补丁后再审批。");

        var items = patch["replacements"] as JsonArray;
        if (items is null || items.Count is < 1 or > MaxReplacements)
            throw new ArgumentException($"补丁需包含 1–{MaxReplacements} 条替换。");

        var content = currentContent;
        var applied = new List<Replacement>();
        foreach (var node in items)
        {
            if (node is not JsonObject item) throw new ArgumentException("替换项格式不正确。");
            var find = item["find"]?.GetValue<string>() ?? "";
            var replace = item["replace"]?.GetValue<string>() ?? "";
            var reason = item["reason"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(find) || find.Length > MaxFindLength)
                throw new ArgumentException("find 不能为空且不超过 2000 字符。");
            if (string.IsNullOrWhiteSpace(replace) || replace.Length > MaxReplaceLength)
                throw new ArgumentException("replace 不能为空且不超过 4000 字符。");
            if (string.Equals(find, replace, StringComparison.Ordinal))
                throw new ArgumentException("替换前后内容相同，属于无效补丁。");

            var first = content.IndexOf(find, StringComparison.Ordinal);
            if (first < 0)
                throw new ArgumentException("补丁片段在当前脚本中找不到，可能已被其他修改覆盖。");
            if (content.IndexOf(find, first + find.Length, StringComparison.Ordinal) >= 0)
                throw new ArgumentException("补丁片段在当前脚本中不唯一，拒绝批量替换。");
            if (ForbiddenPatterns.Any(pattern => replace.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("替换片段包含禁止的脚本能力（网络请求 / 动态执行 / 存储访问）。");

            content = string.Concat(content.AsSpan(0, first), replace, content.AsSpan(first + find.Length));
            applied.Add(new Replacement(find, replace, reason));
        }

        var bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes is < 64 or > MaxFileBytes)
            throw new ArgumentException("补丁后的脚本大小超出允许范围。");
        if (!content.Contains(RequiredExports[target], StringComparison.Ordinal))
            throw new ArgumentException($"补丁后的脚本必须保留全局导出 {RequiredExports[target]}。");

        return new ValidationResult(content, applied, before);
    }

    public static string Sha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}

public sealed record JsPatchApplyResult(string Path, string Url, string? BackupPath, string Sha256);

/// <summary>
/// 审批通过后写入项目级覆盖（assets/projects/{code}/），不改模板与平台内置文件。
/// 旧内容备份到 gitignored 的建模数据目录；写入用临时文件 + 原子替换。
/// </summary>
public sealed class JsPatchStore(string webRoot, string projectsRoot)
{
    public async Task<JsPatchApplyResult> ApplyAsync(string projectCode, string fileName,
        string currentContent, string newContent, CancellationToken cancellationToken = default)
    {
        if (!JsPatchValidator.AllowedFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("目标文件只能是 layout.js / mapping.js。");

        var target = Path.Combine(webRoot, "assets", "projects", projectCode, fileName);
        var directory = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("项目级资源目录无效。");
        Directory.CreateDirectory(directory);

        // 备份当前生效内容（可能来自项目覆盖 / 模板 / 平台内置），落到 gitignored 目录。
        var backupDirectory = Path.Combine(projectsRoot, projectCode, "modeling", "js-patch-backups");
        Directory.CreateDirectory(backupDirectory);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(backupDirectory, $"{fileName}.{stamp}.bak");
        await File.WriteAllTextAsync(backupPath, currentContent, cancellationToken);

        var temporary = $"{target}.tmp-{Guid.NewGuid():N}";
        try
        {
            await File.WriteAllTextAsync(temporary, newContent, cancellationToken);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return new JsPatchApplyResult(target, $"/assets/projects/{projectCode}/{fileName}", backupPath,
            JsPatchValidator.Sha256(newContent));
    }
}
