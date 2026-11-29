using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record PhotoCalibrationRecord(string Id, string ProjectCode, string SceneId, string SceneVersion,
    string? PhotoAssetId, string Status, string EvidenceLevel, string CalibrationJson,
    double? MedianPx, double? P95Px, double? WorldMedianMm, int SampleCount, string CreatedBy,
    DateTimeOffset CreatedAt);

/// <summary>
/// 照片标定库（P4）。标定结果与场景版本绑定：场景换版本后旧标定不可直接复用，
/// 必须重新求解——否则"看起来对得上"只是旧参数碰巧还凑合。
/// </summary>
public sealed class PhotoCalibrationStore(PlatformDatabase database)
{
    private const string Columns = """
        id, project_code, scene_id, scene_version, photo_asset_id, status, evidence_level,
        calibration_json, median_px, p95_px, world_median_mm, sample_count, created_by, created_at
        """;

    public async Task<PhotoCalibrationRecord> SaveAsync(string project, string sceneId, string sceneVersion,
        string? photoAssetId, JsonObject calibration, string actor, CancellationToken cancellationToken = default)
    {
        var status = calibration["status"]?.GetValue<string>() ?? "unverified";
        var evidence = calibration["evidenceLevel"]?.GetValue<string>() ?? "E0";
        if (status is not ("pass" or "fail" or "unverified"))
            throw new ArgumentException("标定状态只能是 pass / fail / unverified。");
        if (evidence is not ("E0" or "E1" or "E2"))
            throw new ArgumentException("证据等级只能是 E0 / E1 / E2。");
        if (status == "pass" && evidence == "E0")
            throw new ArgumentException("通过的标定不能标成 E0；请检查验证点与误差口径。");
        var validate = calibration["validate"] as JsonObject;
        var id = Guid.NewGuid().ToString("D");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO photo_calibrations
            (id, project_code, scene_id, scene_version, photo_asset_id, status, evidence_level,
             calibration_json, median_px, p95_px, world_median_mm, sample_count, created_by, created_at)
            VALUES (@id, @project, @scene, @version, @photo, @status, @evidence,
                    @json, @median, @p95, @world, @samples, @actor, @now)
            """, connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        command.Parameters.AddWithValue("@version", sceneVersion);
        command.Parameters.AddWithValue("@photo", photoAssetId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@evidence", evidence);
        command.Parameters.AddWithValue("@json", calibration.ToJsonString());
        command.Parameters.AddWithValue("@median", Number(validate, "medianPx"));
        command.Parameters.AddWithValue("@p95", Number(validate, "p95Px"));
        command.Parameters.AddWithValue("@world", Number(validate, "worldMedianMm"));
        command.Parameters.AddWithValue("@samples", (calibration["validate"]?["count"]?.GetValue<int>() ?? 0));
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new PhotoCalibrationRecord(id, project, sceneId, sceneVersion, photoAssetId, status, evidence,
            calibration.ToJsonString(), Number(validate, "medianPx"), Number(validate, "p95Px"),
            Number(validate, "worldMedianMm"), calibration["validate"]?["count"]?.GetValue<int>() ?? 0,
            actor, DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<PhotoCalibrationRecord>> ListAsync(string project, string sceneId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"""
            SELECT {Columns} FROM photo_calibrations
            WHERE project_code = @project AND scene_id = @scene ORDER BY created_at DESC
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@scene", sceneId);
        var records = new List<PhotoCalibrationRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) records.Add(Read(reader));
        return records;
    }

    public async Task<PhotoCalibrationRecord?> GetAsync(string project, string id,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"SELECT {Columns} FROM photo_calibrations WHERE project_code = @project AND id = @id", connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static double? Number(JsonObject? node, string key)
    {
        if (node?[key] is not JsonValue value) return null;
        return value.TryGetValue<double>(out var number) ? number : null;
    }

    private static PhotoCalibrationRecord Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"), reader.GetString("scene_id"),
        reader.GetString("scene_version"),
        reader.IsDBNull(reader.GetOrdinal("photo_asset_id")) ? null : reader.GetGuid("photo_asset_id").ToString("D"),
        reader.GetString("status"), reader.GetString("evidence_level"), reader.GetString("calibration_json"),
        reader.IsDBNull(reader.GetOrdinal("median_px")) ? null : reader.GetDouble("median_px"),
        reader.IsDBNull(reader.GetOrdinal("p95_px")) ? null : reader.GetDouble("p95_px"),
        reader.IsDBNull(reader.GetOrdinal("world_median_mm")) ? null : reader.GetDouble("world_median_mm"),
        reader.GetInt32("sample_count"), reader.GetString("created_by"), reader.GetDateTime("created_at"));
}
