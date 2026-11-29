using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record ModelJobCompletion(bool Accepted, string Status, bool Discarded, string Reason);

/// <summary>
/// 建模作业队列:数据库表 + 租约,不引入消息中间件。规则:
///   - 只有 queued(或租约过期的 running)能被领取,领取即 attempt+1 并记 worker;
///   - 取消:queued/waiting_input 直接 cancelled,running 置 cancel_requested 由 Worker 自行退出;
///   - 提交结果必须来自当前 worker 且作业仍在 running,取消后的迟到结果只留诊断、不改状态。
/// </summary>
public sealed class ModelJobStore(PlatformDatabase database, ModelingOptions options)
{
    private const string Columns = """
        id, project_code, asset_id, kind, status, attempt, progress, stage, cancel_requested,
        lease_until, worker, input_json, output_json, error_json, created_by, created_at, updated_at
        """;

    public async Task<ModelJob> CreateAsync(string project, string? assetId, string kind, string? inputJson,
        string actor, CancellationToken cancellationToken = default)
    {
        kind = (kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length is < 2 or > 24 || kind.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '-')))
            throw new ArgumentException("作业类型需为 2–24 位字母、数字、. 或 -。");
        if (inputJson is not null && inputJson.Length > options.MaxJobInputLength)
            throw new ArgumentException($"作业输入超出 {options.MaxJobInputLength} 字符上限。");
        var id = Guid.NewGuid().ToString("D");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO model_jobs
            (id, project_code, asset_id, kind, status, attempt, progress, stage, cancel_requested,
             lease_until, worker, input_json, output_json, error_json, created_by, created_at, updated_at)
            VALUES (@id, @project, @assetId, @kind, 'queued', 0, 0, 'queued', 0,
                    NULL, NULL, @input, NULL, NULL, @actor, @now, @now)
            """, connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@assetId", assetId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@input", inputJson ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (await GetAsync(project, id, cancellationToken))!;
    }

    public async Task<ModelJob?> GetAsync(string project, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            $"SELECT {Columns} FROM model_jobs WHERE project_code = @project AND id = @id LIMIT 1", connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>Worker 只带作业 ID 回来,按 ID 反查(归属项目仍有服务端核对)。</summary>
    public async Task<ModelJob?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            $"SELECT {Columns} FROM model_jobs WHERE id = @id LIMIT 1", connection);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<ModelJob>> ListAsync(string project, int take = 50,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, 200);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM model_jobs WHERE project_code = @project
            ORDER BY created_at DESC LIMIT @take
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@take", take);
        var jobs = new List<ModelJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(Read(reader));
        return jobs;
    }

    public async Task<ModelJob?> CancelAsync(string project, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using (var command = new MySqlCommand("""
            UPDATE model_jobs
            SET stage = CASE WHEN status = 'running' THEN 'cancel-requested' ELSE 'cancelled' END,
                status = CASE WHEN status IN ('queued', 'waiting_input') THEN 'cancelled' ELSE 'cancel_requested' END,
                updated_at = @now
            WHERE project_code = @project AND id = @id AND status IN ('queued', 'running', 'waiting_input')
            """, connection))
        {
            command.Parameters.AddWithValue("@project", project);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                return await GetAsync(project, id, cancellationToken); // 终态:原样返回,不报错
        }
        return await GetAsync(project, id, cancellationToken);
    }

    /// <summary>续租:长任务必须定期心跳,否则租约过期会被重新领取。</summary>
    public async Task<bool> HeartbeatAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE model_jobs
            SET lease_until = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @lease SECOND), updated_at = @now
            WHERE id = @id AND status = 'running'
            """, connection);
        command.Parameters.AddWithValue("@lease", options.LeaseSeconds);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Worker 领取:queued 或租约过期的 running;用 SKIP LOCKED 让多个 Worker 并行不抢同一条。</summary>
    public async Task<ModelJob?> ClaimAsync(string worker, CancellationToken cancellationToken = default)
    {
        worker = (worker ?? "").Trim();
        if (worker.Length is < 1 or > 64) throw new ArgumentException("worker 标识需为 1–64 个字符。");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string? id;
        await using (var select = new MySqlCommand($"""
            SELECT id FROM model_jobs
            WHERE status = 'queued' OR (status = 'running' AND (lease_until IS NULL OR lease_until < UTC_TIMESTAMP(6)))
            ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED
            """, connection, transaction))
        {
            // CHAR(36) 会被连接器映射成 Guid，直接 as string 会得到 null 并被误判成"没有作业"。
            var raw = await select.ExecuteScalarAsync(cancellationToken);
            id = raw switch
            {
                Guid guid => guid.ToString("D"),
                string text => text,
                _ => null
            };
        }
        if (id is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }
        await using (var update = new MySqlCommand("""
            UPDATE model_jobs
            SET status = 'running', attempt = attempt + 1, progress = 0, stage = 'claimed',
                worker = @worker, lease_until = DATE_ADD(UTC_TIMESTAMP(6), INTERVAL @lease SECOND),
                updated_at = @now
            WHERE id = @id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("@worker", worker);
            update.Parameters.AddWithValue("@lease", options.LeaseSeconds);
            update.Parameters.AddWithValue("@now", DateTime.UtcNow);
            update.Parameters.AddWithValue("@id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        string project;
        await using (var lookup = new MySqlCommand("SELECT project_code FROM model_jobs WHERE id = @id", connection, transaction))
        {
            lookup.Parameters.AddWithValue("@id", id);
            project = (string)(await lookup.ExecuteScalarAsync(cancellationToken))!;
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetAsync(project, id, cancellationToken);
    }

    /// <summary>
    /// 提交结果。取消后的迟到结果只登记诊断:状态保持 cancelled,输出仍留存供排查,
    /// 绝不因为晚到而把已取消的作业改成成功。
    /// </summary>
    public async Task<ModelJobCompletion> CompleteAsync(string id, string worker, string status, int progress,
        string? stage, string? outputJson, string? errorJson, CancellationToken cancellationToken = default)
    {
        if (!ModelJobStatus.All.Contains(status))
            throw new ArgumentException($"作业状态不合法:{status}。");
        worker = (worker ?? "").Trim();
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string? project;
        string? currentStatus;
        bool cancelRequested;
        string? currentWorker;
        await using (var select = new MySqlCommand("""
            SELECT project_code, status, cancel_requested, worker FROM model_jobs WHERE id = @id FOR UPDATE
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("@id", id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new ModelJobCompletion(false, "", false, "作业不存在。");
            }
            project = reader.GetString("project_code");
            currentStatus = reader.GetString("status");
            cancelRequested = reader.GetBoolean("cancel_requested") || reader.GetString("status") == ModelJobStatus.CancelRequested;
            currentWorker = reader.GetString("worker");
        }
        if (!string.Equals(currentWorker, worker, StringComparison.Ordinal) ||
            currentStatus is not (ModelJobStatus.Running or ModelJobStatus.CancelRequested))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ModelJobCompletion(false, currentStatus ?? "", false, "作业不在当前 worker 的执行期。");
        }
        var finalStatus = cancelRequested ? ModelJobStatus.Cancelled : status;
        await using (var update = new MySqlCommand("""
            UPDATE model_jobs
            SET status = @status, progress = @progress, stage = @stage,
                output_json = @output, error_json = @error, lease_until = NULL, updated_at = @now
            WHERE id = @id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("@status", finalStatus);
            update.Parameters.AddWithValue("@progress", Math.Clamp(progress, 0, 100));
            update.Parameters.AddWithValue("@stage", (stage ?? finalStatus)[..Math.Min((stage ?? finalStatus).Length, 40)]);
            update.Parameters.AddWithValue("@output", outputJson ?? (object)DBNull.Value);
            update.Parameters.AddWithValue("@error", errorJson ?? (object)DBNull.Value);
            update.Parameters.AddWithValue("@now", DateTime.UtcNow);
            update.Parameters.AddWithValue("@id", id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new ModelJobCompletion(true, finalStatus, cancelRequested,
            cancelRequested ? "作业已取消,迟到结果仅登记诊断。" : "");
    }

    private static ModelJob Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"),
        reader.IsDBNull(reader.GetOrdinal("asset_id")) ? null : reader.GetGuid("asset_id").ToString("D"),
        reader.GetString("kind"), reader.GetString("status"), reader.GetInt32("attempt"),
        reader.GetInt32("progress"), reader.GetString("stage"), reader.GetBoolean("cancel_requested"),
        reader.IsDBNull(reader.GetOrdinal("lease_until")) ? null : reader.GetDateTime("lease_until"),
        reader.IsDBNull(reader.GetOrdinal("worker")) ? null : reader.GetString("worker"),
        reader.IsDBNull(reader.GetOrdinal("input_json")) ? null : reader.GetString("input_json"),
        reader.IsDBNull(reader.GetOrdinal("output_json")) ? null : reader.GetString("output_json"),
        reader.IsDBNull(reader.GetOrdinal("error_json")) ? null : reader.GetString("error_json"),
        reader.GetString("created_by"), reader.GetDateTime("created_at"), reader.GetDateTime("updated_at"));
}
