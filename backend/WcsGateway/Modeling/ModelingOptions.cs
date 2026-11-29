namespace WcsGateway.Modeling;

/// <summary>
/// 建模子系统配置。Worker 用共享令牌鉴权(服务身份,不占用户会话),
/// 令牌未配置时 Worker 端点整体 404——没配就不该暴露入口。
/// </summary>
public sealed class ModelingOptions
{
    /// <summary>最小长度 16;为空表示本环境不接 Worker。</summary>
    public string WorkerToken { get; set; } = "";
    public int LeaseSeconds { get; set; } = 90;
    public long MaxAssetBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxAssetsPerProject { get; set; } = 500;
    public int MaxJobInputLength { get; set; } = 20000;

    public bool HasWorker => !string.IsNullOrWhiteSpace(WorkerToken);

    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(WorkerToken) && WorkerToken.Length < 16)
            throw new ArgumentException("Modeling:WorkerToken 至少 16 个字符。");
        if (LeaseSeconds is < 15 or > 900)
            throw new ArgumentException("Modeling:LeaseSeconds 范围为 15–900 秒。");
        if (MaxAssetBytes is < 1024 * 1024 or > 500L * 1024 * 1024)
            throw new ArgumentException("Modeling:MaxAssetBytes 范围为 1MB–500MB。");
        if (MaxAssetsPerProject is < 1 or > 5000)
            throw new ArgumentException("Modeling:MaxAssetsPerProject 范围为 1–5000。");
        if (MaxJobInputLength is < 1024 or > 200000)
            throw new ArgumentException("Modeling:MaxJobInputLength 范围为 1024–200000。");
    }
}

/// <summary>
/// 作业状态契约:区分"正常完成 / 需补录 / 终止失败",前端不能只显示百分比。
/// 只有 running 且租约未过期的 attempt 能提交结果,迟到结果不改有效草稿。
/// </summary>
public static class ModelJobStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string WaitingInput = "waiting_input";
    public const string CancelRequested = "cancel_requested";
    public const string Cancelled = "cancelled";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public static readonly string[] All =
        [Queued, Running, WaitingInput, CancelRequested, Cancelled, Succeeded, Failed];
}

public sealed record ModelAsset(string Id, string ProjectCode, string Kind, string DisplayName, string FileName,
    long SizeBytes, string Sha256, string ContentType, string StoragePath, string UploadedBy, DateTimeOffset CreatedAt);

public sealed record ModelJob(string Id, string ProjectCode, string? AssetId, string Kind, string Status, int Attempt,
    int Progress, string Stage, bool CancelRequested, DateTimeOffset? LeaseUntil, string? Worker,
    string? InputJson, string? OutputJson, string? ErrorJson, string CreatedBy, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
