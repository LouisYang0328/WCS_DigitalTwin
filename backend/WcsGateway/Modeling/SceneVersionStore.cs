using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record SceneVersionInfo(string Id, string ProjectCode, string SceneId, string Version,
    string? ParentVersion, string Status, string DocHash, int ObjectCount, string? SourceJobId,
    string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);

public sealed record SceneChangesetRecord(string Id, string IdempotencyKey, string ChangeSetId, string BaseVersion,
    string? ResultVersion, string Status, string? ReportJson, string CreatedBy, DateTimeOffset CreatedAt);

/// <summary>
/// 场景版本库：每个版本不可变，发布只是移动指针。
///   - 版本号显式给出时必须未被占用（同版本重复导入=冲突，不能覆盖已发布内容）；
///   - 自动版本号用 draft-N，冲突时重试，不覆盖；
///   - 发布在同一事务里把旧 published 降为 archived，避免两个"当前版本"；
///   - 变更集按幂等键唯一，重复提交返回上次结果，不会产生两个草稿。
/// </summary>
public sealed class SceneVersionStore(PlatformDatabase database)
{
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
                return (await GetInfoAsync(project, sceneId, target, cancellationToken))!;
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
        await using var command = new MySqlCommand($"""
            SELECT {Columns}, doc_json FROM model_scenes
            WHERE project_code = @project AND scene_id = @scene AND version = @version LIMIT 1
            """, connection);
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
        return await GetInfoAsync(project, sceneId, version, cancellationToken);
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
        await using var command = new MySqlCommand("""
            SELECT id, idempotency_key, change_set_id, base_version, result_version, status, report_json,
                   created_by, created_at
            FROM model_changesets
            WHERE project_code = @project AND scene_id = @scene AND idempotency_key = @key LIMIT 1
            """, connection);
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

    public async Task RecordChangesetAsync(string project, string sceneId, string key, string changeSetId,
        string baseVersion, string? resultVersion, string status, string? reportJson, string actor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO model_changesets
            (id, project_code, scene_id, idempotency_key, change_set_id, base_version, result_version,
             status, report_json, created_by, created_at)
            VALUES (@id, @project, @scene, @key, @changeSet, @base, @result, @status, @report, @actor, @now)
            """, connection);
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

    private async Task<SceneVersionInfo?> GetInfoAsync(string project, string sceneId, string version,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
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
