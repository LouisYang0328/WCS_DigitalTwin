using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed class AiOptions
{
    /// <summary>总开关；关闭时只保留离线启发式，不发起任何外部调用。</summary>
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "https://api.deepseek.com/chat/completions";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "deepseek-chat";
    public int TimeoutSeconds { get; set; } = 45;
    public int MaxChanges { get; set; } = 20;

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public void Validate()
    {
        if (TimeoutSeconds is < 5 or > 180) throw new ArgumentException("Ai:TimeoutSeconds 范围为 5–180。");
        if (MaxChanges is < 1 or > 100) throw new ArgumentException("Ai:MaxChanges 范围为 1–100。");
        if (!string.IsNullOrWhiteSpace(Endpoint) && !Uri.TryCreate(Endpoint, UriKind.Absolute, out _))
            throw new ArgumentException("Ai:Endpoint 必须是绝对 URL。");
    }
}

public sealed record AiProposalDraft(JsonObject ChangeSet, string Rationale, string Provider, string Model);

/// <summary>
/// AI 提案提供方。约束（P5）：
///   * 只产出"变更集草稿"，不直接改场景版本；
///   * 任何提案都必须通过 ChangeSetApplier 的字段白名单与范围校验；
///   * 提案进入待审批队列，人工批准后才走与手工变更相同的路径。
/// </summary>
public interface IAiProposalProvider
{
    string Name { get; }
    string Model { get; }
    Task<AiProposalDraft> ProposeAsync(string project, string sceneId, string baseVersion, JsonObject document,
        string? hint, CancellationToken cancellationToken);
}

/// <summary>
/// 离线启发式：只做"明显可判定"的修正（朝向吸附到 90° 整数倍），
/// 不猜尺寸、不改模板、不动绑定。没有建议时返回空变更集并说明原因。
/// </summary>
public sealed class HeuristicProposalProvider(AiOptions options) : IAiProposalProvider
{
    public string Name => "heuristic";
    public string Model => "rules-v1";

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
}

/// <summary>
/// DeepSeek/OpenAI 兼容接口：只在配置了 ApiKey 时启用。提示词只发送必要字段（对象 ID/类型/
/// 尺寸/朝向/假定值），不发送文件路径、密钥或整份原始图纸；返回内容必须能通过变更集校验。
/// </summary>
public sealed class DeepSeekProposalProvider(AiOptions options, ILogger<DeepSeekProposalProvider> logger,
    IHttpClientFactory httpClientFactory) : IAiProposalProvider
{
    public string Name => "deepseek";
    public string Model => options.Model;

    public async Task<AiProposalDraft> ProposeAsync(string project, string sceneId, string baseVersion,
        JsonObject document, string? hint, CancellationToken cancellationToken)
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

        var request = new JsonObject
        {
            ["model"] = options.Model,
            ["temperature"] = 0.1,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray(
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = """
                        你是工业 CAD 场景的修正助手。只输出 JSON：
                        {"rationale":"...","changes":[{"objectId":"...","field":"yawDeg|size.width|size.length|size.height|params.xxx","after":数值或字符串,"unit":"m|deg|text"}]}
                        规则：不得修改 id/kind/floor/source；不确定就不要提；每条变更必须给理由；最多 20 条。
                        """
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = JsonSerializer.Serialize(new
                    {
                        sceneId, baseVersion, hint = hint ?? "",
                        objects
                    })
                })
        };

        using var client = httpClientFactory.CreateClient("ai");
        using var message = new HttpRequestMessage(HttpMethod.Post, options.Endpoint)
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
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
        catch (JsonException error)
        {
            throw new ArgumentException($"AI 响应不是预期结构：{error.Message}");
        }
        JsonObject parsed;
        try
        {
            parsed = JsonNode.Parse(content) as JsonObject
                ?? throw new ArgumentException("AI 未返回 JSON 对象");
        }
        catch (JsonException error)
        {
            throw new ArgumentException($"AI 输出无法解析为 JSON：{error.Message}");
        }

        var changes = parsed["changes"] as JsonArray ?? [];
        var changeSet = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["projectCode"] = project,
            ["changeSetId"] = $"ai-{Guid.NewGuid():N}"[..20],
            ["baseVersion"] = baseVersion,
            ["idempotencyKey"] = $"ai-{Guid.NewGuid():N}",
            ["author"] = "ai-deepseek",
            ["origin"] = "ai",
            ["evidence"] = new JsonObject
            {
                ["level"] = "E0",
                ["refs"] = new JsonArray($"model:{options.Model}"),
                ["note"] = "AI 提案，须人工确认后才能生成版本"
            },
            ["changes"] = changes.DeepClone()
        };
        var rationale = parsed["rationale"]?.GetValue<string>() ?? "AI 未提供理由";
        logger.LogInformation("AI proposal generated: {Count} changes, model {Model}", changes.Count, options.Model);
        return new AiProposalDraft(changeSet, rationale, Name, options.Model);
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
        return (await GetAsync(project, id, cancellationToken))!;
    }

    public async Task<AiProposalRecord?> GetAsync(string project, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            $"SELECT {Columns} FROM ai_proposals WHERE project_code = @project AND id = @id LIMIT 1", connection);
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
        if (status is not ("approved" or "rejected"))
            throw new ArgumentException("提案决定只能是 approved / rejected。");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE ai_proposals
            SET status = @status, decided_by = @actor, decided_at = @now,
                result_version = @result, error_json = @error
            WHERE project_code = @project AND id = @id AND status = 'pending'
            """, connection);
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
