using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

/// <summary>
/// 供应商中立的模型配置。所有 OpenAI 兼容厂商只换 Endpoint / ApiKey / Model 即可切换，
/// Key 只由服务端持有（gitignored 的 appsettings.Local.json 或 Ai__* 环境变量），
/// capabilities 只下发状态与模型名，绝不回显密钥。
/// </summary>
public sealed class AiOptions
{
    /// <summary>总开关；关闭时只保留离线启发式，不发起任何外部调用。</summary>
    public bool Enabled { get; set; }

    /// <summary>厂商标识，仅用于提案记录/日志，不决定协议。</summary>
    public string Provider { get; set; } = "deepseek";

    /// <summary>OpenAI 兼容的 Chat Completions 完整 URL。</summary>
    public string Endpoint { get; set; } = "https://api.deepseek.com/chat/completions";

    public string ApiKey { get; set; } = "";

    /// <summary>文本/代码模型。DeepSeek 当前在售且支持图像理解的是 deepseek-flash。</summary>
    public string Model { get; set; } = "deepseek-flash";

    /// <summary>视觉模型；留空则复用 Model。换到不支持图片的模型时把 SupportsVision 设为 false。</summary>
    public string VisionModel { get; set; } = "";

    /// <summary>该厂商/模型是否支持图片输入；不支持时照片提案直接拒绝，不发无效请求。</summary>
    public bool SupportsVision { get; set; } = true;

    /// <summary>是否支持 response_format=json_object；部分本地推理服务不支持，可关闭。</summary>
    public bool SupportsJsonMode { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 45;
    public int MaxChanges { get; set; } = 20;

    /// <summary>内联图片上限，默认 8MB（DeepSeek 单图上限 32MB / 请求体 48MB）。</summary>
    public int MaxImageBytes { get; set; } = 8 * 1024 * 1024;

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);
    public bool IsLive => Enabled && HasKey;
    public string EffectiveVisionModel => string.IsNullOrWhiteSpace(VisionModel) ? Model : VisionModel;

    public void Validate()
    {
        if (TimeoutSeconds is < 5 or > 180) throw new ArgumentException("Ai:TimeoutSeconds 范围为 5–180。");
        if (MaxChanges is < 1 or > 100) throw new ArgumentException("Ai:MaxChanges 范围为 1–100。");
        if (MaxImageBytes is < 1024 * 1024 or > 32 * 1024 * 1024)
            throw new ArgumentException("Ai:MaxImageBytes 范围为 1MB–32MB。");
        if (IsLive && string.IsNullOrWhiteSpace(Endpoint))
            throw new ArgumentException("启用模型服务时，Ai:Endpoint 不能为空。");
        if (!string.IsNullOrWhiteSpace(Endpoint) && !Uri.TryCreate(Endpoint, UriKind.Absolute, out _))
            throw new ArgumentException("Ai:Endpoint 必须是绝对 URL。");
        if (string.IsNullOrWhiteSpace(Provider) || Provider.Length > 32)
            throw new ArgumentException("Ai:Provider 需为 1–32 个字符。");
        if (string.IsNullOrWhiteSpace(Model)) throw new ArgumentException("Ai:Model 不能为空。");
    }

    /// <summary>按项目解析配置时复制一份，避免改动全局单例。</summary>
    public AiOptions Clone() => new()
    {
        Enabled = Enabled,
        Provider = Provider,
        Endpoint = Endpoint,
        ApiKey = ApiKey,
        Model = Model,
        VisionModel = VisionModel,
        SupportsVision = SupportsVision,
        SupportsJsonMode = SupportsJsonMode,
        TimeoutSeconds = TimeoutSeconds,
        MaxChanges = MaxChanges,
        MaxImageBytes = MaxImageBytes
    };
}

public sealed record AiProposalDraft(JsonObject ChangeSet, string Rationale, string Provider, string Model);

/// <summary>照片输入：base64 data URL + 结构化证据（资产 ID / 标定 ID / 误差），不发送文件路径。</summary>
public sealed record AiPhotoInput(string DataUrl, JsonObject Evidence);

/// <summary>
/// AI 提案提供方。约束（P5）：
///   * 只产出"草稿"，不直接改场景版本、不直接写文件；
///   * 场景提案必须通过 ChangeSetApplier 的字段白名单与范围校验；
///   * JS 补丁必须通过 JsPatchValidator 并进入待审批队列。
/// </summary>
public interface IAiProposalProvider
{
    string Name { get; }
    string Model { get; }
    string VisionModel { get; }
    bool SupportsVision { get; }
    bool SupportsJsPatch { get; }

    Task<AiProposalDraft> ProposeAsync(string project, string sceneId, string baseVersion, JsonObject document,
        string? hint, CancellationToken cancellationToken);

    Task<AiProposalDraft> ProposePhotoAsync(string project, string sceneId, string baseVersion, JsonObject document,
        string? hint, AiPhotoInput photo, CancellationToken cancellationToken);

    Task<AiProposalDraft> ProposeJsPatchAsync(string project, string sceneId, string targetFile,
        string currentContent, JsonObject document, string? hint, CancellationToken cancellationToken);
}

/// <summary>
/// OpenAI 兼容通道：文本 / 视觉 / 代码补丁共用同一个 HTTP 客户端，
/// 换厂商只改配置，不改这里。不发送文件路径、密钥或整份原始图纸。
/// </summary>
public sealed class AiChatClient(AiOptions options, IHttpClientFactory httpClientFactory,
    ILogger<AiChatClient> logger)
{
    /// <param name="jsonMode">问答类自然语言回复传 false，避免强制 response_format=json_object。</param>
    public async Task<string> CompleteAsync(string model, JsonArray messages,
        CancellationToken cancellationToken, bool jsonMode = true)
    {
        var request = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0.1,
            ["messages"] = messages
        };
        if (jsonMode && options.SupportsJsonMode)
            request["response_format"] = new JsonObject { ["type"] = "json_object" };

        if (string.IsNullOrWhiteSpace(options.Endpoint))
            throw new ArgumentException("服务商网址不能为空。");
        using var client = httpClientFactory.CreateClient("ai");
        using var message = new HttpRequestMessage(HttpMethod.Post, options.Endpoint)
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")
        };
        try
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
        catch (FormatException)
        {
            throw new ArgumentException("API Key 格式无效（包含非法字符或换行）。");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var response = await client.SendAsync(message, timeout.Token);
        var raw = await response.Content.ReadAsStringAsync(timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ArgumentException($"AI 接口返回 {response.StatusCode}：{raw[..Math.Min(raw.Length, 300)]}");

        string content;
        try
        {
            content = JsonNode.Parse(raw)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw new ArgumentException($"AI 响应不是预期结构：{error.Message}");
        }
        if (string.IsNullOrWhiteSpace(content)) throw new ArgumentException("AI 返回了空内容。");
        logger.LogInformation("AI call ok: provider {Provider} model {Model} chars {Length}",
            options.Provider, model, content.Length);
        return content;
    }

    public static JsonObject ParseJsonObject(string content)
    {
        try
        {
            return JsonNode.Parse(content) as JsonObject ?? throw new ArgumentException("AI 未返回 JSON 对象");
        }
        catch (JsonException error)
        {
            throw new ArgumentException($"AI 输出无法解析为 JSON：{error.Message}");
        }
    }
}

/// <summary>
/// 离线启发式：只做"明显可判定"的修正（朝向吸附到 90° 整数倍）。
/// 照片理解与代码补丁需要真实模型，离线模式明确拒绝而不是伪造结果。
/// </summary>
public sealed class HeuristicProposalProvider(AiOptions options) : IAiProposalProvider
{
    public string Name => "heuristic";
    public string Model => "rules-v1";
    public string VisionModel => "rules-v1";
    public bool SupportsVision => false;
    public bool SupportsJsPatch => false;

    private const string OfflineHint = "当前是离线启发式（未配置 Ai__Enabled / Ai__ApiKey），该能力需要模型服务。";

    public Task<AiProposalDraft> ProposeAsync(string project, string sceneId, string baseVersion,
        JsonObject document, string? hint, CancellationToken cancellationToken)
    {
        var changes = new JsonArray();
        var notes = new List<string>();
        foreach (var node in document["objects"]?.AsArray() ?? [])
        {
            if (node is not JsonObject item) continue;
            if (changes.Count >= options.MaxChanges) break;
            var id = item["id"]?.GetValue<string>() ?? "";
            var yaw = item["yawDeg"] is JsonValue value && value.TryGetValue<double>(out var parsed) ? parsed : 0;
            var snapped = Math.Round(yaw / 90.0, MidpointRounding.AwayFromZero) * 90.0;
            if (Math.Abs(snapped - yaw) < 1e-9 || Math.Abs(snapped - yaw) > 1.5) continue;
            changes.Add(new JsonObject
            {
                ["objectId"] = id,
                ["field"] = "yawDeg",
                ["before"] = yaw,
                ["after"] = snapped,
                ["unit"] = "deg",
                ["allowedRange"] = new JsonArray(-360, 360),
                ["evidenceRef"] = "rule:axis-snap"
            });
            notes.Add($"{id} 朝向 {yaw:0.###}° 接近 {snapped:0}°，吸附到轴对齐");
        }

        var changeSet = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["proposalType"] = "scene",
            ["projectCode"] = project,
            ["changeSetId"] = $"ai-{Guid.NewGuid():N}"[..20],
            ["baseVersion"] = baseVersion,
            ["idempotencyKey"] = $"ai-{Guid.NewGuid():N}",
            ["author"] = "ai-heuristic",
            ["origin"] = "ai",
            ["evidence"] = new JsonObject
            {
                ["level"] = "E0",
                ["refs"] = new JsonArray("rule:axis-snap"),
                ["note"] = "离线规则：只做明显的轴对齐吸附，需人工确认"
            },
            ["changes"] = changes
        };
        var rationale = notes.Count > 0
            ? string.Join("；", notes)
            : "没有可自动判定的修正；建议人工检查假定高度、缺编号对象与占位对象。";
        return Task.FromResult(new AiProposalDraft(changeSet, rationale, Name, Model));
    }

    public Task<AiProposalDraft> ProposePhotoAsync(string project, string sceneId, string baseVersion,
        JsonObject document, string? hint, AiPhotoInput photo, CancellationToken cancellationToken) =>
        throw new ArgumentException(OfflineHint);

    public Task<AiProposalDraft> ProposeJsPatchAsync(string project, string sceneId, string targetFile,
        string currentContent, JsonObject document, string? hint, CancellationToken cancellationToken) =>
        throw new ArgumentException(OfflineHint);
}

/// <summary>
/// 在线提供方：OpenAI 兼容协议，可指向 DeepSeek / OpenAI / 通义 / 本地 vLLM 等。
/// 三种提案共用一个通道；输出都是"待审批草稿"，由端点做各自的确定性校验。
/// </summary>
public sealed class OpenAiCompatibleProposalProvider(AiOptions options, AiChatClient chat) : IAiProposalProvider
{
    public string Name => options.Provider;
    public string Model => options.Model;
    public string VisionModel => options.EffectiveVisionModel;
    public bool SupportsVision => options.SupportsVision;
    public bool SupportsJsPatch => true;

    private static JsonArray ObjectSummary(JsonObject document)
    {
        var objects = new JsonArray();
        foreach (var node in (document["objects"]?.AsArray() ?? []).Take(200))
        {
            if (node is not JsonObject item) continue;
            objects.Add(new JsonObject
            {
                ["id"] = item["id"]?.GetValue<string>(),
                ["kind"] = item["kind"]?.GetValue<string>(),
                ["floor"] = item["floor"]?.GetValue<string>(),
                ["yawDeg"] = item["yawDeg"]?.GetValue<double>(),
                ["size"] = item["size"]?.DeepClone(),
                ["assumed"] = item["assumed"]?.DeepClone()
            });
        }
        return objects;
    }

    private static JsonObject SceneChangeSet(string project, string baseVersion, string origin,
        JsonObject evidence, JsonArray changes) => new()
        {
            ["schemaVersion"] = 1,
            ["proposalType"] = "scene",
            ["projectCode"] = project,
            ["changeSetId"] = $"ai-{Guid.NewGuid():N}"[..20],
            ["baseVersion"] = baseVersion,
            ["idempotencyKey"] = $"ai-{Guid.NewGuid():N}",
            ["author"] = origin,
            ["origin"] = "ai",
            ["evidence"] = evidence,
            ["changes"] = changes
        };

    public async Task<AiProposalDraft> ProposeAsync(string project, string sceneId, string baseVersion,
        JsonObject document, string? hint, CancellationToken cancellationToken)
    {
        var messages = new JsonArray(
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = """
                    你是工业 CAD 场景的修正助手。只输出 JSON：
                    {"rationale":"...","changes":[{"objectId":"...","field":"yawDeg|size.width|size.length|size.height|position.x|position.y|position.z|params.xxx","after":数值或字符串,"unit":"m|deg|text"}]}
                    规则：不得修改 id/kind/floor/source；不确定就不要提；每条变更必须给理由；最多 20 条。
                    """
            },
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = JsonSerializer.Serialize(new
                {
                    sceneId, baseVersion, hint = hint ?? "", objects = ObjectSummary(document)
                })
            });
        var parsed = AiChatClient.ParseJsonObject(await chat.CompleteAsync(Model, messages, cancellationToken));
        var changes = parsed["changes"] as JsonArray ?? [];
        return new AiProposalDraft(
            SceneChangeSet(project, baseVersion, "ai-text", new JsonObject
            {
                ["level"] = "E0",
                ["refs"] = new JsonArray($"model:{Model}"),
                ["note"] = "AI 文本提案，须人工确认后才能生成版本"
            }, (JsonArray)changes.DeepClone()),
            parsed["rationale"]?.GetValue<string>() ?? "AI 未提供理由", Name, Model);
    }

    public async Task<AiProposalDraft> ProposePhotoAsync(string project, string sceneId, string baseVersion,
        JsonObject document, string? hint, AiPhotoInput photo, CancellationToken cancellationToken)
    {
        var messages = new JsonArray(
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = """
                    你是工业现场照片与三维模型的比对助手。照片是现场实拍，JSON 是当前场景对象与标定误差。
                    只输出 JSON：
                    {"rationale":"...","changes":[{"objectId":"...","field":"yawDeg|size.width|size.length|size.height|position.x|position.y|position.z","after":数值,"unit":"m|deg","reason":"照片中可见的依据"}]}
                    规则：只针对照片中确实能看到的差异提修正；不得修改 id/kind/floor/source；
                    无法从照片确认的一律不提；每条变更写明照片依据；最多 20 条。
                    """
            },
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = JsonSerializer.Serialize(new
                        {
                            sceneId, baseVersion, hint = hint ?? "",
                            evidence = photo.Evidence, objects = ObjectSummary(document)
                        })
                    },
                    new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = photo.DataUrl }
                    })
            });
        var parsed = AiChatClient.ParseJsonObject(
            await chat.CompleteAsync(VisionModel, messages, cancellationToken));
        var changes = (JsonArray)(parsed["changes"] as JsonArray ?? []).DeepClone();
        var evidence = new JsonObject
        {
            ["level"] = "E2",
            ["refs"] = new JsonArray($"model:{VisionModel}", "photo:evidence"),
            ["note"] = "AI 照片提案，须人工确认后才能生成版本",
            ["photoEvidence"] = photo.Evidence.DeepClone()
        };
        var changeSet = SceneChangeSet(project, baseVersion, "ai-photo", evidence, changes);
        changeSet["proposalType"] = "photo";
        return new AiProposalDraft(changeSet,
            parsed["rationale"]?.GetValue<string>() ?? "AI 未提供理由", Name, VisionModel);
    }

    public async Task<AiProposalDraft> ProposeJsPatchAsync(string project, string sceneId, string targetFile,
        string currentContent, JsonObject document, string? hint, CancellationToken cancellationToken)
    {
        var messages = new JsonArray(
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = """
                    你是三维场景脚本的维护助手。目标文件是浏览器全局脚本，下面是它的当前全文与 CAD 解析出的场景对象摘要。
                    只输出 JSON：
                    {"rationale":"...","replacements":[{"find":"当前文件中精确且唯一的一段原文","replace":"替换后的片段","reason":"..."}]}
                    规则：
                    * find 必须是当前文件里逐字存在、且只出现一次的片段（含缩进与换行），通常 1–5 行；
                    * 不要输出整份文件，不要新增网络请求、动态执行、DOM 存储访问；
                    * 保留文件原有的全局导出（如 window.WCS_CONVEYOR_LAYOUT）与整体结构；
                    * 不确定就不要提，最多 10 条替换。
                    """
            },
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = JsonSerializer.Serialize(new
                {
                    sceneId, targetFile, hint = hint ?? "",
                    currentContent, objects = ObjectSummary(document)
                })
            });
        var parsed = AiChatClient.ParseJsonObject(await chat.CompleteAsync(Model, messages, cancellationToken));
        var replacements = (JsonArray)(parsed["replacements"] as JsonArray ?? []).DeepClone();
        var patch = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["proposalType"] = "js-patch",
            ["projectCode"] = project,
            ["changeSetId"] = $"ai-{Guid.NewGuid():N}"[..20],
            ["idempotencyKey"] = $"ai-{Guid.NewGuid():N}",
            ["author"] = "ai-patch",
            ["origin"] = "ai",
            ["targetFile"] = targetFile,
            ["baseSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(currentContent)))
                .ToLowerInvariant(),
            ["evidence"] = new JsonObject
            {
                ["level"] = "E0",
                ["refs"] = new JsonArray($"model:{Model}", "cad:scene-document"),
                ["note"] = "AI 生成的前端 JS 补丁，须人工审批后写入项目级覆盖"
            },
            ["replacements"] = replacements
        };
        return new AiProposalDraft(patch,
            parsed["rationale"]?.GetValue<string>() ?? "AI 未提供理由", Name, Model);
    }
}

public sealed record AiProposalRecord(string Id, string ProjectCode, string SceneId, string BaseVersion,
    string Status, string Provider, string Model, string ChangeSetJson, string? Rationale, string CreatedBy,
    DateTimeOffset CreatedAt, string? DecidedBy, DateTimeOffset? DecidedAt, string? ResultVersion, string? ErrorJson);

public sealed class AiProposalStore(PlatformDatabase database)
{
    private const string Columns = """
        id, project_code, scene_id, base_version, status, provider, model, changeset_json, rationale,
        created_by, created_at, decided_by, decided_at, result_version, error_json
        """;

    public async Task<AiProposalRecord> CreateAsync(string project, string sceneId, string baseVersion,
        AiProposalDraft draft, string actor, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("D");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO ai_proposals
            (id, project_code, scene_id, base_version, status, provider, model, changeset_json, rationale,
             created_by, created_at, decided_by, decided_at, result_version, error_json)
            VALUES (@id, @project, @scene, @base, 'pending', @provider, @model, @json, @rationale,
                    @actor, @now, NULL, NULL, NULL, NULL)
            """, connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@base", baseVersion);
        command.Parameters.AddWithValue("@provider", draft.Provider);
        command.Parameters.AddWithValue("@model", draft.Model);
        command.Parameters.AddWithValue("@json", draft.ChangeSet.ToJsonString());
        command.Parameters.AddWithValue("@rationale", draft.Rationale);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (await GetAsync(connection, project, id, cancellationToken))!;
    }

    public async Task<AiProposalRecord?> GetAsync(string project, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await GetAsync(connection, project, id, cancellationToken);
    }

    internal static async Task<AiProposalRecord?> GetAsync(MySqlConnection connection, string project, string id,
        CancellationToken cancellationToken, MySqlTransaction? transaction = null)
    {
        var sql = $"SELECT {Columns} FROM ai_proposals WHERE project_code = @project AND id = @id LIMIT 1";
        if (transaction is not null) sql += " FOR UPDATE";
        await using var command = new MySqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<AiProposalRecord>> ListAsync(string project, string sceneId, string? status,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM ai_proposals
            WHERE project_code = @project AND scene_id = @scene AND (@status IS NULL OR status = @status)
            ORDER BY created_at DESC LIMIT 100
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@status", string.IsNullOrWhiteSpace(status) ? DBNull.Value : status);
        var records = new List<AiProposalRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Read(reader));
        return records;
    }

    public async Task<bool> DecideAsync(string project, string id, string status, string actor,
        string? resultVersion, string? errorJson, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await DecideAsync(connection, null, project, id, status, actor, resultVersion, errorJson, cancellationToken);
    }

    internal static async Task<bool> DecideAsync(MySqlConnection connection, MySqlTransaction? transaction,
        string project, string id, string status, string actor, string? resultVersion, string? errorJson,
        CancellationToken cancellationToken)
    {
        if (status is not ("approved" or "rejected"))
            throw new ArgumentException("提案决定只能是 approved / rejected。");
        await using var command = new MySqlCommand("""
            UPDATE ai_proposals
            SET status = @status, decided_by = @actor, decided_at = @now,
                result_version = @result, error_json = @error
            WHERE project_code = @project AND id = @id AND status = 'pending'
            """, connection, transaction);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@result", resultVersion ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@error", errorJson ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static AiProposalRecord Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"), reader.GetString("scene_id"),
        reader.GetString("base_version"), reader.GetString("status"), reader.GetString("provider"),
        reader.GetString("model"), reader.GetString("changeset_json"),
        reader.IsDBNull(reader.GetOrdinal("rationale")) ? null : reader.GetString("rationale"),
        reader.GetString("created_by"), reader.GetDateTime("created_at"),
        reader.IsDBNull(reader.GetOrdinal("decided_by")) ? null : reader.GetString("decided_by"),
        reader.IsDBNull(reader.GetOrdinal("decided_at")) ? null : reader.GetDateTime("decided_at"),
        reader.IsDBNull(reader.GetOrdinal("result_version")) ? null : reader.GetString("result_version"),
        reader.IsDBNull(reader.GetOrdinal("error_json")) ? null : reader.GetString("error_json"));
}
