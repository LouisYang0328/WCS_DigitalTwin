using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record SceneVersionInfo(string Id, string ProjectCode, string SceneId, string Version,
    string? ParentVersion, string Status, string DocHash, int ObjectCount, string? SourceJobId,
    string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);

public sealed record SceneChangesetRecord(string Id, string IdempotencyKey, string ChangeSetId, string BaseVersion,
    string? ResultVersion, string Status, string? ReportJson, string CreatedBy, DateTimeOffset CreatedAt);

public sealed record AtomicSceneChangeResult(bool Replayed, SceneVersionInfo? Info, string? ResultVersion,
    string? Conflict, string ReportJson);

public enum SceneMutationStatus
{
    Created,
    Replayed,
    Missing,
    Conflict,
    Rejected
}

public sealed record ManualSceneChangeResult(SceneMutationStatus Status, string? Detail = null,
    SceneVersionInfo? Info = null, int Applied = 0, string? ResultVersion = null,
    JsonObject? Report = null, ValidationReport? Validation = null);

public sealed record SceneProposalApprovalResult(SceneMutationStatus Status, string? Detail = null,
    SceneVersionInfo? Info = null, AiProposalRecord? Proposal = null, ValidationReport? Report = null);

/// <summary>
/// 场景版本库：每个版本不可变，发布只是移动指针。
///   - 版本号显式给出时必须未被占用（同版本重复导入=冲突，不能覆盖已发布内容）；
///   - 自动版本号用 draft-N，冲突时重试，不覆盖；
///   - 发布在同一事务里把旧 published 降为 archived，避免两个"当前版本"；
///   - 变更集按幂等键唯一，重复提交返回上次结果，不会产生两个草稿。
/// </summary>
public sealed class SceneVersionStore(PlatformDatabase database)
{
    private const string Busy = "场景正在被并发修改，请稍后重试。";
    private const string RequestHashField = "_manualRequestHash";
    private const string RejectionField = "_manualRejection";
    private const string InvalidChangeSet = "变更集未通过校验。";
    private const string InvalidScene = "变更后的文档未通过校验。";
    private const string StaleManualBase = "基线不是最新版本，请拉取最新草稿后重新提交变更。";
    private const string StaleProposalBase = "基线已过期，提案作废；请基于最新版本重新生成。";
    private const string StaleProposalJson = """{"code":"STALE_BASE","detail":"基线已过期"}""";
    private const string Columns = """
        id, project_code, scene_id, version, parent_version, status, doc_hash, object_count,
        source_job_id, created_by, created_at, published_at
        """;

    public async Task<SceneVersionInfo> ImportAsync(string project, string sceneId, string docJson, string? version,
        string? parentVersion, string? sourceJobId, int objectCount, string actor,
        CancellationToken cancellationToken = default)
    {
        var hash = Hash(docJson);
        var id = Guid.NewGuid().ToString("D");
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var target = string.IsNullOrWhiteSpace(version) ? await NextVersionAsync(project, sceneId, cancellationToken) : version!.Trim();
            try
            {
                await using var connection = await database.OpenAsync(cancellationToken);
                await using var command = new MySqlCommand("""
                    INSERT INTO model_scenes
                    (id, project_code, scene_id, version, parent_version, status, doc_json, doc_hash,
                     object_count, source_job_id, created_by, created_at, published_at)
                    VALUES (@id, @project, @scene, @version, @parent, 'draft', @doc, @hash,
                            @objects, @job, @actor, @now, NULL)
                    """, connection);
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@project", project);
                command.Parameters.AddWithValue("@scene", sceneId);
                command.Parameters.AddWithValue("@version", target);
                command.Parameters.AddWithValue("@parent", parentVersion ?? (object)DBNull.Value);
                command.Parameters.AddWithValue("@doc", docJson);
                command.Parameters.AddWithValue("@hash", hash);
                command.Parameters.AddWithValue("@objects", objectCount);
                command.Parameters.AddWithValue("@job", sourceJobId ?? (object)DBNull.Value);
                command.Parameters.AddWithValue("@actor", actor);
                command.Parameters.AddWithValue("@now", DateTime.UtcNow);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return (await GetInfoAsync(connection, project, sceneId, target, cancellationToken))!;
            }
            catch (MySqlException ex) when (ex.Number == 1062)
            {
                if (!string.IsNullOrWhiteSpace(version))
                    throw new ArgumentException($"版本 {version} 已存在；已发布版本不可覆盖，请用变更集产生新版本。");
                // 自动编号冲突：重新取号，最多 20 次。
            }
        }
        throw new IOException("无法分配新的场景版本号，请检查 model_scenes 表。");
    }

    public async Task<IReadOnlyList<SceneVersionInfo>> ListAsync(string project, string sceneId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM model_scenes WHERE project_code = @project AND scene_id = @scene
            ORDER BY created_at DESC
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var versions = new List<SceneVersionInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) versions.Add(Read(reader));
        return versions;
    }

    /// <summary>项目下出现过的场景 ID（未指定 sceneId 时用于列表页）。</summary>
    public async Task<IReadOnlyList<string>> ListSceneIdsAsync(string project,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT DISTINCT scene_id FROM model_scenes WHERE project_code = @project ORDER BY scene_id", connection);
        command.Parameters.AddWithValue("@project", project);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString("scene_id"));
        return ids;
    }

    public async Task<(string DocJson, SceneVersionInfo Info)?> GetAsync(string project, string sceneId,
        string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await GetAsync(connection, null, project, sceneId, version, cancellationToken);
    }

    private static async Task<(string DocJson, SceneVersionInfo Info)?> GetAsync(MySqlConnection connection,
        MySqlTransaction? transaction, string project, string sceneId, string version, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand($"""
            SELECT {Columns}, doc_json FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene AND version = @version LIMIT 1
            """, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@version", version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetString("doc_json"), Read(reader));
    }

    /// <summary>当前发布版本：Runtime 只读这一份，未发布则返回空。</summary>
    public async Task<(string DocJson, SceneVersionInfo Info)?> GetPublishedAsync(string project, string sceneId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns}, doc_json FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene AND status = 'published'
            ORDER BY published_at DESC LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetString("doc_json"), Read(reader));
    }

    public async Task<SceneVersionInfo?> PublishAsync(string project, string sceneId, string version, string actor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string? targetId;
        await using (var find = new MySqlCommand("""
            SELECT id FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene AND version = @version FOR UPDATE
            """, connection, transaction))
        {
            find.Parameters.AddWithValue("@project", project);
            find.Parameters.AddWithValue("@scene", sceneId);
            find.Parameters.AddWithValue("@version", version);
            var raw = await find.ExecuteScalarAsync(cancellationToken);
            targetId = raw switch { Guid guid => guid.ToString("D"), string text => text, _ => null };
        }
        if (targetId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }
        await using (var demote = new MySqlCommand("""
            UPDATE model_scenes SET status = 'archived'
            WHERE project_code = @project AND scene_id = @scene AND status = 'published'
            """, connection, transaction))
        {
            demote.Parameters.AddWithValue("@project", project);
            demote.Parameters.AddWithValue("@scene", sceneId);
            await demote.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var promote = new MySqlCommand("""
            UPDATE model_scenes SET status = 'published', published_at = @now
            WHERE id = @id
            """, connection, transaction))
        {
            promote.Parameters.AddWithValue("@id", targetId);
            promote.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await promote.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var audit = new MySqlCommand("""
            INSERT INTO audit_logs (actor, action, target, detail, created_at)
            VALUES (@actor, 'model.publish', @target, @detail, @now)
            """, connection, transaction))
        {
            audit.Parameters.AddWithValue("@actor", actor);
            audit.Parameters.AddWithValue("@target", $"{project}/{sceneId}");
            audit.Parameters.AddWithValue("@detail", $"version={version}");
            audit.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetInfoAsync(connection, project, sceneId, version, cancellationToken);
    }

    /// <summary>并发保护：变更集只能基于当前最新版本；否则必须重新拉取基线。</summary>
    public async Task<bool> IsHeadAsync(string project, string sceneId, string version,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT version FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene
            ORDER BY created_at DESC LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var head = await command.ExecuteScalarAsync(cancellationToken) as string;
        return string.Equals(head, version, StringComparison.Ordinal);
    }

    public async Task<SceneChangesetRecord?> FindChangesetAsync(string project, string sceneId, string key,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await FindChangesetAsync(connection, null, project, sceneId, key, cancellationToken);
    }

    private static async Task<SceneChangesetRecord?> FindChangesetAsync(MySqlConnection connection,
        MySqlTransaction? transaction, string project, string sceneId, string key, CancellationToken cancellationToken)
    {
        var sql = """
            SELECT id, idempotency_key, change_set_id, base_version, result_version, status, report_json,
                   created_by, created_at
            FROM model_changesets
            WHERE project_code = @project AND scene_id = @scene AND idempotency_key = @key LIMIT 1
            """;
        if (transaction is not null) sql += " FOR UPDATE";
        await using var command = new MySqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new SceneChangesetRecord(reader.GetGuid("id").ToString("D"), reader.GetString("idempotency_key"),
            reader.GetString("change_set_id"), reader.GetString("base_version"),
            reader.IsDBNull(reader.GetOrdinal("result_version")) ? null : reader.GetString("result_version"),
            reader.GetString("status"),
            reader.IsDBNull(reader.GetOrdinal("report_json")) ? null : reader.GetString("report_json"),
            reader.GetString("created_by"), reader.GetDateTime("created_at"));
    }

    private static async Task RecordChangesetAsync(MySqlConnection connection, MySqlTransaction transaction,
        string project, string sceneId, string key, string changeSetId,
        string baseVersion, string? resultVersion, string status, string? reportJson, string actor,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            INSERT INTO model_changesets
            (id, project_code, scene_id, idempotency_key, change_set_id, base_version, result_version,
             status, report_json, created_by, created_at)
            VALUES (@id, @project, @scene, @key, @changeSet, @base, @result, @status, @report, @actor, @now)
            """, connection, transaction);
        command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@changeSet", changeSetId);
        command.Parameters.AddWithValue("@base", baseVersion);
        command.Parameters.AddWithValue("@result", resultVersion ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@report", reportJson ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>校验基线、保存新版本和记录幂等结果在同一事务中完成。</summary>
    public Task<ManualSceneChangeResult> CommitManualChangeAsync(string project, string sceneId, string baseVersion,
        JsonObject changeSet, string key, string changeSetId, string actor, CancellationToken cancellationToken = default)
    {
        var requestHash = Hash(baseVersion + "\n" + changeSet.ToJsonString());
        return RunSceneMutationAsync(project, async (connection, transaction, _, token) =>
        {
            var existing = await FindChangesetAsync(connection, transaction, project, sceneId, key, token);
            if (existing is not null)
                return ReplayManualChange(existing, requestHash);

            var versions = await LockSceneVersionsAsync(connection, transaction, project, sceneId, token);
            if (!versions.Contains(baseVersion, StringComparer.OrdinalIgnoreCase))
                return new ManualSceneChangeResult(SceneMutationStatus.Missing, "基线版本不存在。");
            if (versions[0] != baseVersion)
                return new ManualSceneChangeResult(SceneMutationStatus.Conflict, StaleManualBase);

            var baseline = await GetAsync(connection, transaction, project, sceneId, baseVersion, token);
            if (baseline is null)
                return new ManualSceneChangeResult(SceneMutationStatus.Missing, "基线版本不存在。");
            var nextVersion = AllocateVersion(versions);
            var change = ApplyChange(baseline.Value.DocJson, changeSet, project, nextVersion);
            var report = ValidationJson(change.Report);
            var storedReport = (JsonObject)report.DeepClone();
            storedReport[RequestHashField] = requestHash;
            if (change.Document is null)
            {
                var detail = change.Validation is null ? InvalidChangeSet : InvalidScene;
                storedReport[RejectionField] = detail;
                await RecordChangesetAsync(connection, transaction, project, sceneId, key, changeSetId, baseVersion,
                    null, "rejected", storedReport.ToJsonString(), actor, token);
                return new ManualSceneChangeResult(SceneMutationStatus.Rejected, detail, Report: report);
            }

            var info = await InsertDraftAsync(connection, transaction, project, sceneId, baseVersion, nextVersion,
                change.Document, change.Report.Summary.Objects, actor, token);
            await RecordChangesetAsync(connection, transaction, project, sceneId, key, changeSetId, baseVersion,
                nextVersion, "applied", storedReport.ToJsonString(), actor, token);
            return new ManualSceneChangeResult(SceneMutationStatus.Created, Info: info, Applied: change.Applied,
                ResultVersion: nextVersion, Report: report, Validation: change.Validation);
        }, new ManualSceneChangeResult(SceneMutationStatus.Conflict, Busy), cancellationToken);
    }

    private static ManualSceneChangeResult ReplayManualChange(SceneChangesetRecord existing, string requestHash)
    {
        var report = existing.ReportJson is null ? null : JsonNode.Parse(existing.ReportJson) as JsonObject;
        var priorHash = report?[RequestHashField]?.ToString();
        // 老版本人工变更未保存请求摘要，保留仅按幂等键重放的规则。
        if ((priorHash is not null && priorHash != requestHash) || report?["requestHash"] is not null)
            return new ManualSceneChangeResult(SceneMutationStatus.Conflict, "该幂等键已用于另一项操作。");

        var detail = report?[RejectionField]?.ToString()
            ?? (report?["target"]?.ToString() == "change-set" ? InvalidChangeSet : InvalidScene);
        report?.Remove(RequestHashField);
        report?.Remove(RejectionField);
        return existing.ResultVersion is { Length: > 0 } version
            ? new ManualSceneChangeResult(SceneMutationStatus.Replayed, ResultVersion: version, Report: report)
            : new ManualSceneChangeResult(SceneMutationStatus.Rejected, detail, Report: report);
    }

    /// <summary>锁定提案并原子保存审批决定及其场景草稿。</summary>
    public Task<SceneProposalApprovalResult> ApproveSceneProposalAsync(string project, string id, string? sceneId,
        string actor, CancellationToken cancellationToken = default) =>
        RunSceneMutationAsync(project, async (connection, transaction, _, token) =>
        {
            var proposal = await AiProposalStore.GetAsync(connection, project, id, token, transaction);
            if (proposal is null)
                return new SceneProposalApprovalResult(SceneMutationStatus.Missing, "提案不存在。");
            if (proposal.Status != "pending")
                return new SceneProposalApprovalResult(SceneMutationStatus.Conflict, $"提案已是 {proposal.Status} 状态。");
            var target = proposal.SceneId;
            if (!string.IsNullOrWhiteSpace(sceneId) && !string.Equals(target, sceneId.Trim(), StringComparison.OrdinalIgnoreCase))
                return new SceneProposalApprovalResult(SceneMutationStatus.Conflict, "提案不属于指定场景。");

            var versions = await LockSceneVersionsAsync(connection, transaction, project, target, token);
            if (versions.FirstOrDefault() != proposal.BaseVersion)
            {
                await DecideProposalAsync(connection, transaction, proposal, "rejected", actor, null, StaleProposalJson, token);
                return new SceneProposalApprovalResult(SceneMutationStatus.Conflict, StaleProposalBase);
            }

            var baseline = await GetAsync(connection, transaction, project, target, proposal.BaseVersion, token);
            if (baseline is null)
                return new SceneProposalApprovalResult(SceneMutationStatus.Missing, "基线版本不存在。");
            var changeSet = JsonNode.Parse(proposal.ChangeSetJson) as JsonObject
                ?? throw new ArgumentException("提案变更集损坏。");
            var nextVersion = AllocateVersion(versions);
            var change = ApplyChange(baseline.Value.DocJson, changeSet, project, nextVersion);
            if (change.Document is null)
            {
                await DecideProposalAsync(connection, transaction, proposal, "rejected", actor, null,
                    ValidationJson(change.Report).ToJsonString(), token);
                var detail = change.Validation is null ? "提案在应用时未通过校验，已标记拒绝。" : InvalidScene;
                return new SceneProposalApprovalResult(SceneMutationStatus.Rejected, detail, Report: change.Report);
            }

            var info = await InsertDraftAsync(connection, transaction, project, target, proposal.BaseVersion, nextVersion,
                change.Document, change.Report.Summary.Objects, actor, token);
            await DecideProposalAsync(connection, transaction, proposal, "approved", actor, nextVersion, null, token);
            var approved = await AiProposalStore.GetAsync(connection, project, id, token, transaction)
                ?? throw new InvalidOperationException("已审批的提案不存在。");
            return new SceneProposalApprovalResult(SceneMutationStatus.Created, Info: info, Proposal: approved);
        }, new SceneProposalApprovalResult(SceneMutationStatus.Conflict, Busy), cancellationToken);

    private static async Task DecideProposalAsync(MySqlConnection connection, MySqlTransaction transaction,
        AiProposalRecord proposal, string status, string actor, string? version, string? error, CancellationToken token)
    {
        if (!await AiProposalStore.DecideAsync(connection, transaction, proposal.ProjectCode, proposal.Id, status,
                actor, version, error, token))
            throw new InvalidOperationException("提案已变更，无法保存审批决定。");
    }

    private static AppliedSceneChange ApplyChange(string baselineJson, JsonObject changeSet, string project, string nextVersion)
    {
        var baseline = (JsonObject)JsonNode.Parse(baselineJson)!;
        var outcome = ChangeSetApplier.Apply(baseline, changeSet, project);
        if (outcome.Document is null)
            return new AppliedSceneChange(null, 0, ValidationReport.Create("change-set", outcome.Issues, 0), null);
        outcome.Document["version"] = nextVersion;
        var validated = SceneDocumentValidator.Validate(outcome.Document, project);
        if (validated.Report.Status == "fail")
            return new AppliedSceneChange(null, 0, validated.Report, validated.Report);
        return new AppliedSceneChange(outcome.Document, outcome.Applied,
            ValidationReport.Create("change-set", outcome.Issues, validated.Report.Summary.Objects), validated.Report);
    }

    private sealed record AppliedSceneChange(JsonObject? Document, int Applied, ValidationReport Report,
        ValidationReport? Validation);

    internal static JsonObject ValidationJson(ValidationReport report)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(report, ValidationJsonOptions)!;
        json["checkedAt"] = report.CheckedAt.ToString("O");
        return json;
    }

    private static readonly JsonSerializerOptions ValidationJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>锁住场景版本范围，原子提交照片修正草稿与幂等记录；进程中断只会两者同时提交或同时回退。</summary>
    public Task<AtomicSceneChangeResult> CommitPhotoChangeAsync(string project, string sceneId,
        string baseVersion, JsonObject document, string key, string changeSetId, string requestHash,
        JsonObject report, string actor, CancellationToken cancellationToken = default) =>
        RunSceneMutationAsync(project, async (connection, transaction, projectExists, token) =>
        {
            if (!projectExists)
                return new AtomicSceneChangeResult(false, null, null, "项目不存在。", "{}");

            var existing = await FindChangesetAsync(connection, transaction, project, sceneId, key, token);
            if (existing is not null)
            {
                var storedReport = existing.ReportJson ?? "{}";
                var storedHash = (JsonNode.Parse(storedReport) as JsonObject)?["requestHash"]?.ToString();
                return new AtomicSceneChangeResult(true, null, existing.ResultVersion,
                    storedHash == requestHash ? null : "该幂等键已用于另一项操作。", storedReport);
            }

            var versions = await LockSceneVersionsAsync(connection, transaction, project, sceneId, token);
            if (versions.FirstOrDefault() != baseVersion)
                return new AtomicSceneChangeResult(false, null, null, "场景已有更新，请加载最新草稿并重新配准。", "{}");

            var nextVersion = AllocateVersion(versions);
            var target = (JsonObject)document.DeepClone();
            target["version"] = nextVersion;
            var validated = SceneDocumentValidator.Validate(target, project);
            if (validated.Report.Status == "fail") throw new ArgumentException("修正后的场景未通过数据校验。");
            var info = await InsertDraftAsync(connection, transaction, project, sceneId, baseVersion, nextVersion,
                target, validated.Report.Summary.Objects, actor, token);
            var finalReport = (JsonObject)report.DeepClone();
            finalReport["requestHash"] = requestHash;
            var reportJson = finalReport.ToJsonString();
            await RecordChangesetAsync(connection, transaction, project, sceneId, key, changeSetId, baseVersion,
                nextVersion, "applied", reportJson, actor, token);
            return new AtomicSceneChangeResult(false, info, nextVersion, null, reportJson);
        }, new AtomicSceneChangeResult(false, null, null, "场景正在被并发修改，请使用同一幂等键稍后重试。", "{}"),
            cancellationToken);

    private async Task<T> RunSceneMutationAsync<T>(string project,
        Func<MySqlConnection, MySqlTransaction, bool, CancellationToken, Task<T>> mutation,
        T contentionResult, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await database.OpenAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(
                    System.Data.IsolationLevel.Serializable, cancellationToken);
                // 同项目的场景变更先锁项目行，再锁提案或版本范围，避免并发写入分配同一个草稿号。
                await using var anchor = new MySqlCommand(
                    "SELECT code FROM projects WHERE code = @project FOR UPDATE", connection, transaction);
                anchor.Parameters.AddWithValue("@project", project);
                var projectExists = await anchor.ExecuteScalarAsync(cancellationToken) is not null;
                var result = await mutation(connection, transaction, projectExists, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (MySqlException exception) when (exception.Number is 1213 or 1205)
            {
                if (attempt == 3) return contentionResult;
                await Task.Delay(40 * attempt, cancellationToken);
            }
        }
    }

    private static async Task<List<string>> LockSceneVersionsAsync(MySqlConnection connection,
        MySqlTransaction transaction, string project, string sceneId, CancellationToken cancellationToken)
    {
        // 范围锁也覆盖仍走独立路径的场景导入，并兼容没有 projects 记录的历史场景。
        await using var command = new MySqlCommand("""
            SELECT version FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene ORDER BY created_at DESC, id DESC FOR UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var versions = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) versions.Add(reader.GetString("version"));
        return versions;
    }

    private static string AllocateVersion(IReadOnlyCollection<string> versions)
    {
        var used = new HashSet<string>(versions, StringComparer.OrdinalIgnoreCase);
        var number = used.Count + 1;
        while (used.Contains($"draft-{number}")) number++;
        return $"draft-{number}";
    }

    private static async Task<SceneVersionInfo> InsertDraftAsync(MySqlConnection connection, MySqlTransaction transaction,
        string project, string sceneId, string baseVersion, string nextVersion, JsonObject document, int objectCount,
        string actor, CancellationToken cancellationToken)
    {
        var json = document.ToJsonString();
        var hash = Hash(json);
        var id = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        await using var insert = new MySqlCommand("""
            INSERT INTO model_scenes
            (id, project_code, scene_id, version, parent_version, status, doc_json, doc_hash,
             object_count, source_job_id, created_by, created_at, published_at)
            VALUES (@id,@project,@scene,@version,@base,'draft',@json,@hash,@objects,NULL,@actor,@now,NULL)
            """, connection, transaction);
        insert.Parameters.AddWithValue("@id", id);
        insert.Parameters.AddWithValue("@project", project);
        insert.Parameters.AddWithValue("@scene", sceneId);
        insert.Parameters.AddWithValue("@version", nextVersion);
        insert.Parameters.AddWithValue("@base", baseVersion);
        insert.Parameters.AddWithValue("@json", json);
        insert.Parameters.AddWithValue("@hash", hash);
        insert.Parameters.AddWithValue("@objects", objectCount);
        insert.Parameters.AddWithValue("@actor", actor);
        insert.Parameters.AddWithValue("@now", now.UtcDateTime);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return new SceneVersionInfo(id, project, sceneId, nextVersion, baseVersion, "draft", hash, objectCount,
            null, actor, now, null);
    }

    /// <summary>下一个自动版本号（draft-N）。调用方也可显式给版本号，冲突时按不可变规则拒绝。</summary>
    public async Task<string> NextVersionAsync(string project, string sceneId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM model_scenes WHERE project_code = @project AND scene_id = @scene", connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        return $"draft-{count + 1}";
    }

    private static async Task<SceneVersionInfo?> GetInfoAsync(MySqlConnection connection, string project, string sceneId, string version,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene AND version = @version LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@version", version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static SceneVersionInfo Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"), reader.GetString("scene_id"),
        reader.GetString("version"),
        reader.IsDBNull(reader.GetOrdinal("parent_version")) ? null : reader.GetString("parent_version"),
        reader.GetString("status"), reader.GetString("doc_hash"), reader.GetInt32("object_count"),
        reader.IsDBNull(reader.GetOrdinal("source_job_id")) ? null : reader.GetGuid("source_job_id").ToString("D"),
        reader.GetString("created_by"), reader.GetDateTime("created_at"),
        reader.IsDBNull(reader.GetOrdinal("published_at")) ? null : reader.GetDateTime("published_at"));

    public static string Hash(string json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
}
