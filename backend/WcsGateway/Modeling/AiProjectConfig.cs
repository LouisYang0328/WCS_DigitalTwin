using System.Text.Json;
using System.Text.Json.Serialization;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

/// <summary>
/// 按项目覆盖的 AI 服务配置。字段为 null 表示"继承全局 Ai 配置"，
/// 所以前端只填服务商网址 / 模型 / Key 就能用，其余保持平台默认值。
/// ApiKey 明文只落服务端 data/projects/{code}/ai-config.json（已 gitignore），
/// 任何 HTTP 响应都只回 hasApiKey + apiKeyMasked，绝不回显原文。
/// </summary>
public sealed class AiProjectConfigRecord
{
    public bool? Enabled { get; set; }
    public string? Provider { get; set; }
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
    public string? Model { get; set; }
    public string? VisionModel { get; set; }
    public bool? SupportsVision { get; set; }
    public bool? SupportsJsonMode { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int? MaxImageBytes { get; set; }
    /// <summary>对话日志目录（网关本机绝对路径）；null 或空 = 项目目录下的 log。</summary>
    public string? LogDirectory { get; set; }
}

/// <summary>前端保存请求：ApiKey 留空 = 保留原值，ClearApiKey = 清除；其余空串 = 恢复全局默认。</summary>
public sealed class AiProjectConfigRequest
{
    public bool? Enabled { get; set; }
    public string? Provider { get; set; }
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
    public string? Model { get; set; }
    public string? VisionModel { get; set; }
    public bool? SupportsVision { get; set; }
    public bool? SupportsJsonMode { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int? MaxImageBytes { get; set; }
    /// <summary>对话日志目录：空串 = 恢复默认（项目目录下的 log）。</summary>
    public string? LogDirectory { get; set; }
    public bool ClearApiKey { get; set; }
}

public sealed class AiProjectConfigStore(string projectsRoot, AiOptions globalOptions)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string PathFor(string project) =>
        Path.Combine(projectsRoot, ProjectStore.NormalizeCode(project), "ai-config.json");

    /// <summary>对话日志默认目录：data/projects/{code}/log。</summary>
    public string DefaultLogDirectory(string project) =>
        Path.Combine(projectsRoot, ProjectStore.NormalizeCode(project), "log");

    /// <summary>
    /// 规范化对话日志目录：空 = 默认（返回空串）；否则必须是本机绝对路径，返回去掉结尾分隔符与引号的完整路径。
    /// 只做形状校验，是否可写由 AiAskLogStore.EnsureWritable 在保存前探针确认。
    /// </summary>
    public static string NormalizeLogDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return "";
        var trimmed = directory.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(trimmed))
            throw new ArgumentException("对话日志目录必须是运行网关那台电脑上的绝对路径，例如 D:\\WCS\\logs。");
        string full;
        try { full = TrimEndingSeparator(Path.GetFullPath(trimmed)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("对话日志目录格式无效。");
        }
        return full;
    }

    /// <summary>去掉路径结尾的分隔符，根目录（C:\ 或 /）除外。</summary>
    internal static string TrimEndingSeparator(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrEmpty(Path.GetDirectoryName(trimmed)) ? path : trimmed;
    }

    public async Task<AiProjectConfigRecord?> GetAsync(string project, CancellationToken cancellationToken = default)
    {
        var path = PathFor(project);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<AiProjectConfigRecord>(
                await File.ReadAllTextAsync(path, cancellationToken), JsonOptions);
        }
        catch (JsonException error)
        {
            throw new ArgumentException($"项目 AI 配置文件损坏：{error.Message}");
        }
    }

    public async Task<AiProjectConfigRecord> SaveAsync(string project, AiProjectConfigRequest request,
        CancellationToken cancellationToken = default)
    {
        var code = ProjectStore.NormalizeCode(project);
        ValidateRequest(request);
        var existing = await GetAsync(code, cancellationToken) ?? new AiProjectConfigRecord();
        var next = BuildRecord(existing, request);

        // 合并后按同一套规则校验，非法配置不允许落盘。
        Merge(globalOptions, next).Validate();

        var target = PathFor(code);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.tmp-{Guid.NewGuid():N}";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(next, JsonOptions), cancellationToken);
        File.Move(temporary, target, true);
        return next;
    }

    /// <summary>草稿是否带任何有效字段（连通性测试用：无则直接用已保存配置）。</summary>
    public static bool HasOverrides(AiProjectConfigRequest? request) => request is not null &&
        (request.Enabled.HasValue || !string.IsNullOrWhiteSpace(request.Provider) ||
         !string.IsNullOrWhiteSpace(request.Endpoint) || !string.IsNullOrWhiteSpace(request.Model) ||
         request.VisionModel is not null || request.SupportsVision.HasValue || request.SupportsJsonMode.HasValue ||
         request.TimeoutSeconds.HasValue || request.MaxImageBytes.HasValue ||
         !string.IsNullOrWhiteSpace(request.ApiKey) || request.ClearApiKey);

    /// <summary>请求叠加到已保存记录：留空保留、空串网址/模型恢复全局默认、Key 三态。保存与试连共用。</summary>
    public static AiProjectConfigRecord BuildRecord(AiProjectConfigRecord existing, AiProjectConfigRequest request)
    {
        var next = new AiProjectConfigRecord
        {
            Enabled = request.Enabled ?? existing.Enabled,
            Provider = Optional(request.Provider) ?? existing.Provider,
            Endpoint = Optional(request.Endpoint) ?? existing.Endpoint,
            Model = Optional(request.Model) ?? existing.Model,
            VisionModel = OptionalAllowEmpty(request.VisionModel) ?? existing.VisionModel,
            SupportsVision = request.SupportsVision ?? existing.SupportsVision,
            SupportsJsonMode = request.SupportsJsonMode ?? existing.SupportsJsonMode,
            TimeoutSeconds = request.TimeoutSeconds ?? existing.TimeoutSeconds,
            MaxImageBytes = request.MaxImageBytes ?? existing.MaxImageBytes,
            // 空串 = 恢复默认目录；null（请求未带该字段）= 保留原值。
            LogDirectory = Optional(request.LogDirectory) is { } custom ? NormalizeLogDirectory(custom) : existing.LogDirectory
        };
        if (request.ClearApiKey) next.ApiKey = "";
        else if (!string.IsNullOrWhiteSpace(request.ApiKey)) next.ApiKey = request.ApiKey.Trim();
        else next.ApiKey = existing.ApiKey;
        // 首次填入 Key 时自动启用，避免"填了 Key 却还是离线启发式"的困惑。
        if (next.Enabled is null && !string.IsNullOrEmpty(next.ApiKey)) next.Enabled = true;
        return next;
    }

    public object ToResponse(string project, AiProjectConfigRecord? record)
    {
        var options = Merge(globalOptions, record);
        return new
        {
            configured = record is not null,
            enabled = options.Enabled,
            provider = options.Provider,
            endpoint = options.Endpoint,
            model = options.Model,
            visionModel = options.VisionModel,
            supportsVision = options.SupportsVision,
            supportsJsonMode = options.SupportsJsonMode,
            timeoutSeconds = options.TimeoutSeconds,
            maxImageBytes = options.MaxImageBytes,
            hasApiKey = options.HasKey,
            apiKeyMasked = MaskApiKey(options.ApiKey),
            live = options.IsLive,
            logDirectory = record?.LogDirectory ?? "",
            logDirectoryEffective = EffectiveLogDirectory(project, record?.LogDirectory),
            // 保存后前端可直接用这个对象局部刷新 capabilities.ai，无需整页重载。
            capabilities = Capabilities(options)
        };
    }

    /// <summary>实际生效的对话日志目录：自定义目录不可解析时按默认目录展示（与 AiAskLogStore 的回退一致）。</summary>
    private string EffectiveLogDirectory(string project, string? configured)
    {
        try
        {
            var custom = NormalizeLogDirectory(configured);
            return custom.Length > 0 ? custom : DefaultLogDirectory(project);
        }
        catch (ArgumentException) { return DefaultLogDirectory(project); }
    }

    /// <summary>capabilities.ai 的唯一生成处：只下发状态与模型名，不回显密钥。</summary>
    public static object Capabilities(AiOptions options) => new
    {
        enabled = options.IsLive,
        provider = options.IsLive ? options.Provider : "heuristic",
        model = options.IsLive ? options.Model : "rules-v1",
        visionModel = options.IsLive ? options.EffectiveVisionModel : "",
        supportsVision = options.IsLive && options.SupportsVision,
        supportsJsPatch = options.IsLive
    };

    /// <summary>sk-****尾号：保留前 3 位与后 4 位，中间全部隐藏。</summary>
    public static string MaskApiKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        if (key.Length <= 8) return "****";
        var prefixLength = Math.Min(3, key.Length - 4);
        return $"{key[..prefixLength]}****{key[^4..]}";
    }

    public static AiOptions Merge(AiOptions global, AiProjectConfigRecord? record)
    {
        var options = global.Clone();
        if (record is null) return options;
        if (record.Enabled.HasValue) options.Enabled = record.Enabled.Value;
        if (record.Provider is not null) options.Provider = record.Provider;
        if (record.Endpoint is not null) options.Endpoint = record.Endpoint;
        if (record.ApiKey is not null) options.ApiKey = record.ApiKey;
        if (record.Model is not null) options.Model = record.Model;
        if (record.VisionModel is not null) options.VisionModel = record.VisionModel;
        if (record.SupportsVision.HasValue) options.SupportsVision = record.SupportsVision.Value;
        if (record.SupportsJsonMode.HasValue) options.SupportsJsonMode = record.SupportsJsonMode.Value;
        if (record.TimeoutSeconds.HasValue) options.TimeoutSeconds = record.TimeoutSeconds.Value;
        if (record.MaxImageBytes.HasValue) options.MaxImageBytes = record.MaxImageBytes.Value;
        return options;
    }

    private static string? Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? OptionalAllowEmpty(string? value) => value?.Trim();

    public static void ValidateRequest(AiProjectConfigRequest request)
    {
        if (request.ApiKey is { Length: > 512 }) throw new ArgumentException("API Key 过长。");
        if (request.Provider is { Length: > 32 }) throw new ArgumentException("服务商标识需为 1–32 个字符。");
        if (!string.IsNullOrWhiteSpace(request.Endpoint) &&
            (!Uri.TryCreate(request.Endpoint.Trim(), UriKind.Absolute, out var uri) ||
             uri.Scheme is not ("http" or "https")))
            throw new ArgumentException("服务商网址必须是 http/https 绝对 URL。");
        if (request.TimeoutSeconds is < 5 or > 180) throw new ArgumentException("超时范围为 5–180 秒。");
        if (request.MaxImageBytes is < 1024 * 1024 or > 32 * 1024 * 1024)
            throw new ArgumentException("图片上限范围为 1MB–32MB。");
        if (!string.IsNullOrWhiteSpace(request.LogDirectory)) NormalizeLogDirectory(request.LogDirectory);
    }
}

/// <summary>一次解析出的"该项目的 AI 运行态"：有效配置 + provider + 可选的真实 HTTP 通道。</summary>
public sealed record AiRuntime(AiOptions Options, IAiProposalProvider Provider, AiChatClient? Chat);

/// <summary>
/// 按项目解析 provider。全局 AiOptions 仍是离线/默认基线，项目配置只做字段级覆盖；
/// 这样 appsettings.Local.json / Ai__* 环境变量的老用法完全兼容，前端配置优先。
/// </summary>
public sealed class AiProviderFactory(AiOptions global, AiProjectConfigStore store,
    IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory)
{
    public async Task<AiOptions> ResolveOptionsAsync(string project, CancellationToken cancellationToken = default) =>
        AiProjectConfigStore.Merge(global, await store.GetAsync(project, cancellationToken));

    public AiChatClient CreateChatClient(AiOptions options) =>
        new(options, httpClientFactory, loggerFactory.CreateLogger<AiChatClient>());

    public async Task<AiRuntime> ResolveAsync(string project, CancellationToken cancellationToken = default)
    {
        var options = await ResolveOptionsAsync(project, cancellationToken);
        options.Validate();
        if (!options.IsLive) return new AiRuntime(options, new HeuristicProposalProvider(options), null);
        var chat = CreateChatClient(options);
        return new AiRuntime(options, new OpenAiCompatibleProposalProvider(options, chat), chat);
    }

    /// <summary>用表单草稿（可含尚未保存的 Key）叠加已保存配置做试连：不落盘，返回值即真实生效的运行态。</summary>
    public async Task<AiRuntime> ResolveDraftAsync(string project, AiProjectConfigRequest draft,
        CancellationToken cancellationToken = default)
    {
        AiProjectConfigStore.ValidateRequest(draft);
        var existing = await store.GetAsync(project, cancellationToken) ?? new AiProjectConfigRecord();
        var options = AiProjectConfigStore.Merge(global, AiProjectConfigStore.BuildRecord(existing, draft));
        options.Validate();
        if (!options.IsLive) return new AiRuntime(options, new HeuristicProposalProvider(options), null);
        var chat = CreateChatClient(options);
        return new AiRuntime(options, new OpenAiCompatibleProposalProvider(options, chat), chat);
    }
}
