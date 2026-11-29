using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record PhotoEvidenceRecord(string Id, string CalibrationId, string SceneId, string SceneVersion,
    string AssetId, string Mode, double Opacity, string CreatedBy, DateTimeOffset CreatedAt);

/// <summary>Client-rendered evidence is labelled as such; registration binds it to immutable scene/calibration IDs.</summary>
public sealed class PhotoEvidenceStore(PlatformDatabase database)
{
    public async Task<PhotoEvidenceRecord> SaveAsync(string project, PhotoCalibrationRecord calibration,
        string assetId, string mode, double opacity, string actor, CancellationToken cancellationToken)
    {
        var record = new PhotoEvidenceRecord(Guid.NewGuid().ToString("D"), calibration.Id, calibration.SceneId,
            calibration.SceneVersion, assetId, mode, opacity, actor, DateTimeOffset.UtcNow);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO photo_evidence
            (id, project_code, calibration_id, scene_id, scene_version, asset_id, mode, opacity, created_by, created_at)
            VALUES (@id,@project,@calibration,@scene,@version,@asset,@mode,@opacity,@actor,@now)
            """, connection);
        command.Parameters.AddWithValue("@id", record.Id);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@calibration", calibration.Id);
        command.Parameters.AddWithValue("@scene", calibration.SceneId);
        command.Parameters.AddWithValue("@version", calibration.SceneVersion);
        command.Parameters.AddWithValue("@asset", assetId);
        command.Parameters.AddWithValue("@mode", mode);
        command.Parameters.AddWithValue("@opacity", opacity);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@now", record.CreatedAt.UtcDateTime);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return record;
    }

    public async Task<IReadOnlyList<PhotoEvidenceRecord>> ListAsync(string project, string calibrationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, calibration_id, scene_id, scene_version, asset_id, mode, opacity, created_by, created_at
            FROM photo_evidence WHERE project_code=@project AND calibration_id=@calibration ORDER BY created_at DESC
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@calibration", calibrationId);
        var records = new List<PhotoEvidenceRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            records.Add(new PhotoEvidenceRecord(reader.GetGuid("id").ToString("D"), reader.GetGuid("calibration_id").ToString("D"),
                reader.GetString("scene_id"), reader.GetString("scene_version"), reader.GetGuid("asset_id").ToString("D"),
                reader.GetString("mode"), reader.GetDouble("opacity"), reader.GetString("created_by"), reader.GetDateTime("created_at")));
        return records;
    }
}
