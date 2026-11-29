using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WcsGateway.Security;

namespace WcsGateway.Data;

/// <summary>
/// 模板包清单。模板 = 可复用的交付单元:功能点默认、看板预置、场景资源、附加点位,
/// 项目引用模板后再用自身定制覆盖。清单允许未知字段,便于向前兼容。
/// </summary>
public sealed record TemplateManifest
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public Dictionary<string, bool>? Features { get; init; }
    public TemplateDashboardPreset? Dashboard { get; init; }
    /// <summary>建模结构默认值(楼层+库区),新建项目时落库;项目仍可在管理页覆盖。</summary>
    public ProjectModelRequest? Model { get; init; }
    /// <summary>项目主题默认值,项目 theme 优先。</summary>
    public JsonObject? Theme { get; init; }
}

public sealed record TemplateDashboardPreset
{
    public string? Title { get; init; }
    public int? RefreshSeconds { get; init; }
    public int? TaskTarget { get; init; }
    public decimal? TaskRateTarget { get; init; }
    public decimal? CellTarget { get; init; }
    public IReadOnlyList<DashboardPanelRequest>? Panels { get; init; }
}

/// <summary>
/// 模板注册表:启动时扫描 webRoot/templates/{code}/manifest.json。模板目录同时经
/// /templates 静态映射暴露,场景资源(layout.js/mapping.js)按 项目覆盖→模板→平台内置 解析。
/// </summary>
public sealed partial class TemplateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly string _webRoot;
    private readonly IReadOnlyDictionary<string, TemplateManifest> _templates;

    public TemplateStore(string webRoot)
    {
        _webRoot = webRoot;
        _root = Path.Combine(webRoot, "templates");
        var templates = new Dictionary<string, TemplateManifest>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_root))
        {
            foreach (var manifestPath in Directory.GetFiles(_root, "manifest.json", SearchOption.AllDirectories))
            {
                var manifest = ParseManifest(manifestPath);
                if (!templates.TryAdd(manifest.Code, manifest))
                    throw new InvalidOperationException($"模板编码重复:{manifest.Code}。");
            }
        }
        _templates = templates;
    }

    public IReadOnlyList<TemplateManifest> List() =>
        _templates.Values.OrderBy(item => item.Code, StringComparer.Ordinal).ToArray();

    public TemplateManifest? Get(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        // 项目可引用"编码@版本",解析时只取编码,版本仅作记录。
        var key = code.Trim().Split('@')[0];
        return _templates.TryGetValue(key, out var manifest) ? manifest : null;
    }

    /// <summary>模板包的附加点位文件(存在才返回),用于合并进全局点位注册表。</summary>
    public IReadOnlyList<string> AdditionalProfilePaths() => _templates.Keys
        .Select(code => Path.Combine(_root, code, "plc-profiles.json"))
        .Where(File.Exists).ToArray();

    /// <summary>
    /// 场景资源三层解析:assets/projects/{项目}/{文件} → templates/{模板}/{文件} → 平台内置回退。
    /// 返回可直接提供给浏览器的 URL。
    /// </summary>
    public string ResolveSceneAsset(string projectCode, string? templateCode, string fileName, string platformFallbackUrl)
    {
        if (!AssetFileName().IsMatch(fileName)) throw new ArgumentException("场景资源文件名无效。");
        var projectAsset = Path.Combine(_webRoot, "assets", "projects", projectCode, fileName);
        if (File.Exists(projectAsset)) return $"/assets/projects/{projectCode}/{fileName}";
        var template = Get(templateCode);
        if (template is not null)
        {
            var templateAsset = Path.Combine(_root, template.Code, fileName);
            if (File.Exists(templateAsset)) return $"/templates/{template.Code}/{fileName}";
        }
        return platformFallbackUrl;
    }

    /// <summary>模板自带的等价场景文档（templates/{code}/scene.json，存在才返回），供问答与基线导入使用。</summary>
    public string? ResolveSceneDocumentPath(string? templateCode)
    {
        var template = Get(templateCode);
        if (template is null) return null;
        var path = Path.Combine(_root, template.Code, "scene.json");
        return File.Exists(path) ? path : null;
    }

    private static readonly Dictionary<string, string> PlatformAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["layout.js"] = "conveyor-layout.js",
        ["mapping.js"] = "conveyor-s7-mapping.js"
    };

    /// <summary>
    /// 与 ResolveSceneAsset 同序的磁盘路径解析，供 AI 补丁读取"当前真正生效"的脚本文本。
    /// 生成与审批必须走同一套三层解析，否则基线哈希会漂移。
    /// </summary>
    public string? ResolveSceneAssetPath(string projectCode, string? templateCode, string fileName)
    {
        if (!AssetFileName().IsMatch(fileName)) throw new ArgumentException("场景资源文件名无效。");
        var projectAsset = Path.Combine(_webRoot, "assets", "projects", projectCode, fileName);
        if (File.Exists(projectAsset)) return projectAsset;
        var template = Get(templateCode);
        if (template is not null)
        {
            var templateAsset = Path.Combine(_root, template.Code, fileName);
            if (File.Exists(templateAsset)) return templateAsset;
        }
        if (!PlatformAssets.TryGetValue(fileName, out var platformName)) return null;
        var platformAsset = Path.Combine(_webRoot, "assets", platformName);
        return File.Exists(platformAsset) ? platformAsset : null;
    }

    private static TemplateManifest ParseManifest(string path)
    {
        TemplateManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<TemplateManifest>(File.ReadAllText(path), JsonOptions)
                ?? throw new JsonException("模板清单不能为空。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidOperationException($"无法加载模板清单 {path}:{ex.Message}", ex);
        }
        if (!CodePattern().IsMatch(manifest.Code ?? ""))
            throw new InvalidOperationException($"模板编码无效({path}):2–32 位小写字母、数字或横线。");
        if (string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 60)
            throw new InvalidOperationException($"模板名称需为 1–60 个字符({path})。");
        if (string.IsNullOrWhiteSpace(manifest.Version) || manifest.Version.Length > 20)
            throw new InvalidOperationException($"模板版本需为 1–20 个字符({path})。");
        if (manifest.Features is not null)
        {
            foreach (var key in manifest.Features.Keys)
                if (!ProjectFeatures.All.Contains(key))
                    throw new InvalidOperationException($"模板 {manifest.Code} 声明了未知功能点 {key}。");
        }
        // 模板里的建模/主题与项目侧共用同一套校验,坏模板在启动时就失败,不带到运行期。
        if (manifest.Model is not null)
        {
            try { ProjectModelValidator.Validate(manifest.Model); }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException($"模板 {manifest.Code} 的建模配置无效:{ex.Message}");
            }
        }
        try { ProjectThemeValidator.Validate(manifest.Theme); }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"模板 {manifest.Code} 的主题配置无效:{ex.Message}");
        }
        return manifest;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}\\.js$")]
    private static partial Regex AssetFileName();
}
