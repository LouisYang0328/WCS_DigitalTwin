using System.Text.Json;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record ProjectPhotoConfig(bool Enabled = true, bool ManualCorrectionEnabled = true,
    int MinAnchorCount = 6, int MinValidationCount = 4, double MaxMedianPx = 2, double MaxP95Px = 4,
    string DefaultCompareMode = "overlay", double OverlayOpacity = 0.5)
{
    public static readonly ProjectPhotoConfig Default = new();
    public const int ReferenceWidth = 1920;

    public ProjectPhotoConfig Validate()
    {
        if (MinAnchorCount is < 6 or > 100) throw new ArgumentException("求解锚点最少数量范围为 6–100。");
        if (MinValidationCount is < 1 or > 100) throw new ArgumentException("独立验证点最少数量范围为 1–100。");
        if (!double.IsFinite(MaxMedianPx) || MaxMedianPx is <= 0 or > 100 ||
            !double.IsFinite(MaxP95Px) || MaxP95Px < MaxMedianPx || MaxP95Px > 200)
            throw new ArgumentException("中位误差须在 (0,100]，P95 误差须不小于中位误差且不超过 200px。");
        if (DefaultCompareMode is not ("overlay" or "split" or "photo" or "model"))
            throw new ArgumentException("默认比对模式只能为 overlay / split / photo / model。");
        if (!double.IsFinite(OverlayOpacity) || OverlayOpacity is < 0 or > 1)
            throw new ArgumentException("叠加透明度范围为 0–1。");
        return this;
    }
}

public sealed class ProjectPhotoConfigStore(PlatformDatabase database)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ProjectPhotoConfig> GetAsync(string project, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT config_json FROM project_photo_configs WHERE project_code = @project", connection);
        command.Parameters.AddWithValue("@project", project);
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return json is null ? ProjectPhotoConfig.Default
            : (JsonSerializer.Deserialize<ProjectPhotoConfig>(json, JsonOptions)
               ?? throw new InvalidDataException("照片配置已损坏。")).Validate();
    }

    public async Task<ProjectPhotoConfig> SaveAsync(string project, ProjectPhotoConfig config, string actor,
        CancellationToken cancellationToken = default)
    {
        config.Validate();
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        await using var command = new MySqlCommand("""
            INSERT INTO project_photo_configs (project_code, config_json, updated_by, updated_at)
            VALUES (@project, @json, @actor, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE config_json = VALUES(config_json), updated_by = VALUES(updated_by),
                                    updated_at = VALUES(updated_at)
            """, connection, transaction);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@json", json);
        command.Parameters.AddWithValue("@actor", actor);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var audit = new MySqlCommand("""
            INSERT INTO audit_logs (actor, action, target, detail, created_at)
            VALUES (@actor, 'photo-config.update', @project, @json, UTC_TIMESTAMP(6))
            """, connection, transaction);
        audit.Parameters.AddWithValue("@actor", actor);
        audit.Parameters.AddWithValue("@project", project);
        audit.Parameters.AddWithValue("@json", json);
        await audit.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return config;
    }
}
