using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record ObjectBinding(string Id, string ProjectCode, string SceneId, string ObjectId,
    string BusinessCode, string? GatewayId, string Protocol, string? SourceDrawingNo, string? CalibrationId,
    string Status, string Notes, int Revision, string UpdatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record BindingRequest(string? BusinessCode, string? GatewayId, string? Protocol,
    string? SourceDrawingNo, string? CalibrationId, string? Status, string? Notes);

/// <summary>
/// 场景对象 ↔ 业务/网关设备的显式绑定（P3-04）。
/// 绑定是唯一允许把 CAD 对象接到实时数据的通道：没有绑定就没有遥测，页面不得按名称猜。
///   - 一个对象只能有一条绑定，一个业务编号在同一场景内只能绑一个对象（唯一键兜底）；
///   - 跨层设备（floor=*）必须绑定到唯一的网关设备，汇总时单独核对；
///   - 修订号随更新递增，便于"绑定快照"与审计比对。
/// </summary>
public sealed class BindingStore(PlatformDatabase database)
{
    private const string Columns = """
        id, project_code, scene_id, object_id, business_code, gateway_id, protocol,
        source_drawing_no, calibration_id, status, notes, revision, updated_by, created_at, updated_at
        """;

    private static readonly string[] Protocols = ["s7", "modbus", "none"];
    private static readonly string[] Statuses = ["draft", "confirmed", "conflict", "unbound"];

    public async Task<IReadOnlyList<ObjectBinding>> ListAsync(string project, string sceneId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM model_bindings WHERE project_code = @project AND scene_id = @scene
            ORDER BY object_id
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var bindings = new List<ObjectBinding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) bindings.Add(Read(reader));
        return bindings;
    }

    public async Task<ObjectBinding?> GetAsync(string project, string sceneId, string objectId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await GetAsync(connection, project, sceneId, objectId, cancellationToken);
    }

    private static async Task<ObjectBinding?> GetAsync(MySqlConnection connection, string project,
        string sceneId, string objectId, CancellationToken cancellationToken, MySqlTransaction? transaction = null)
    {
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM model_bindings
            WHERE project_code = @project AND scene_id = @scene AND object_id = @object LIMIT 1
            """, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@object", objectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<ObjectBinding> UpsertAsync(string project, string sceneId, string objectId,
        BindingRequest request, string actor, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId) || objectId.Length > 80)
            throw new ArgumentException("对象 ID 需为 1–80 个字符。");
        var businessCode = (request.BusinessCode ?? "").Trim();
        if (businessCode.Length is < 1 or > 40)
            throw new ArgumentException("业务编号需为 1–40 个字符。");
        var protocol = (request.Protocol ?? "none").Trim().ToLowerInvariant();
        if (!Protocols.Contains(protocol))
            throw new ArgumentException($"协议只能是 {string.Join(" / ", Protocols)}。");
        var status = (request.Status ?? "draft").Trim().ToLowerInvariant();
        if (!Statuses.Contains(status))
            throw new ArgumentException($"绑定状态只能是 {string.Join(" / ", Statuses)}。");
        var notes = (request.Notes ?? "").Trim();
        if (notes.Length > 200) throw new ArgumentException("备注最多 200 个字符。");
        var gatewayId = Trim(request.GatewayId, 64);
        var calibrationId = Trim(request.CalibrationId, 64);
        var drawingNo = Trim(request.SourceDrawingNo, 32);

        await using var connection = await database.OpenAsync(cancellationToken);
        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                return await SaveBindingAsync();
            }
            catch (MySqlException error) when (error.Number == 1062)
            {
                // 已释放失败的事务，在新快照中查找业务编号的实际占用者。
                await using var duplicate = new MySqlCommand("""
                    SELECT object_id FROM model_bindings
                    WHERE project_code = @project AND scene_id = @scene AND business_code = @code AND object_id <> @object
                    LIMIT 1
                    """, connection);
                duplicate.Parameters.AddWithValue("@project", project);
                duplicate.Parameters.AddWithValue("@scene", sceneId);
                duplicate.Parameters.AddWithValue("@code", businessCode);
                duplicate.Parameters.AddWithValue("@object", objectId);
                if (await duplicate.ExecuteScalarAsync(cancellationToken) is string owner)
                    throw new ArgumentException($"业务编号 {businessCode} 已绑定到对象 {owner}。");
                // 同一对象被并发创建时，下次 UPDATE 即可保存。
            }
            catch (MySqlException error) when (error.Number == 1213)
            {
                // 对象和业务编号索引可能以不同顺序加锁，重试已回滚的事务。
            }
        }
        throw new ArgumentException("设备绑定刚被其他操作修改，请刷新后重试。");

        async Task<ObjectBinding> SaveBindingAsync()
        {
            await using var transaction = await connection.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted, cancellationToken);
            // 只更新匹配对象键的行，业务编号冲突交给唯一约束拒绝。
            await using var command = new MySqlCommand("""
                UPDATE model_bindings
                SET business_code = @code, gateway_id = @gateway, protocol = @protocol,
                    source_drawing_no = @drawing, calibration_id = @calibration, status = @status,
                    notes = @notes, revision = revision + 1, updated_by = @actor, updated_at = @now
                WHERE project_code = @project AND scene_id = @scene AND object_id = @object
                """, connection, transaction);
            command.Parameters.AddWithValue("@project", project);
            command.Parameters.AddWithValue("@scene", sceneId);
            command.Parameters.AddWithValue("@object", objectId);
            command.Parameters.AddWithValue("@code", businessCode);
            command.Parameters.AddWithValue("@gateway", gatewayId ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@protocol", protocol);
            command.Parameters.AddWithValue("@drawing", drawingNo ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@calibration", calibrationId ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("@status", status);
            command.Parameters.AddWithValue("@notes", notes);
            command.Parameters.AddWithValue("@actor", actor);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                command.CommandText = """
                    INSERT INTO model_bindings
                    (id, project_code, scene_id, object_id, business_code, gateway_id, protocol,
                     source_drawing_no, calibration_id, status, notes, revision, updated_by, created_at, updated_at)
                    VALUES (@id, @project, @scene, @object, @code, @gateway, @protocol,
                            @drawing, @calibration, @status, @notes, 1, @actor, @now, @now)
                    """;
                command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            var binding = await GetAsync(connection, project, sceneId, objectId, cancellationToken, transaction)
                ?? throw new InvalidOperationException("无法读回已保存的设备绑定。");
            await transaction.CommitAsync(cancellationToken);
            return binding;
        }
    }

    public async Task<bool> DeleteAsync(string project, string sceneId, string objectId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            DELETE FROM model_bindings WHERE project_code = @project AND scene_id = @scene AND object_id = @object
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@object", objectId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static string? Trim(string? value, int max)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length > max) throw new ArgumentException($"字段长度超过 {max} 个字符。");
        return text;
    }

    private static ObjectBinding Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"), reader.GetString("scene_id"),
        reader.GetString("object_id"), reader.GetString("business_code"),
        reader.IsDBNull(reader.GetOrdinal("gateway_id")) ? null : reader.GetString("gateway_id"),
        reader.GetString("protocol"),
        reader.IsDBNull(reader.GetOrdinal("source_drawing_no")) ? null : reader.GetString("source_drawing_no"),
        reader.IsDBNull(reader.GetOrdinal("calibration_id")) ? null : reader.GetString("calibration_id"),
        reader.GetString("status"), reader.GetString("notes"), reader.GetInt32("revision"),
        reader.GetString("updated_by"), reader.GetDateTime("created_at"), reader.GetDateTime("updated_at"));
}

/// <summary>绑定审查结论：未绑定、重复、跨层与发布门禁都在这里一次算清。</summary>
public sealed record BindingSummary(int Objects, int Bound, int Unbound, int Confirmed, int Conflicts,
    IReadOnlyList<string> UnboundObjects, IReadOnlyList<string> CrossFloorObjects,
    IReadOnlyList<string> CrossFloorUnbound)
{
    /// <summary>是否满足"关键设备绑定已核对"：没有冲突，且所有跨层设备都已绑定。</summary>
    public bool ReadyToPublish => Conflicts == 0 && CrossFloorUnbound.Count == 0;
}
