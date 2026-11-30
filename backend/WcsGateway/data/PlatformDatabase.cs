using System.Text.Json;
using MySqlConnector;
using WcsGateway.Security;

namespace WcsGateway.Data;

public interface IPlatformSeedStep
{
    Task SeedAsync(MySqlConnection connection, CancellationToken cancellationToken);
}

public sealed class PlatformDatabase
{
    private readonly MySqlOptions _options;
    private readonly SecurityOptions _security;
    private readonly PlatformOptions _platform;
    private readonly ILogger<PlatformDatabase> _logger;
    private readonly IReadOnlyList<IPlatformSeedStep> _seedSteps;
    private MySqlDataSource? _source;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsReady { get; private set; }
    public string? LastError { get; private set; }

    public PlatformDatabase(MySqlOptions options, SecurityOptions security, ILogger<PlatformDatabase> logger,
        IEnumerable<IPlatformSeedStep>? seedSteps = null, PlatformOptions? platform = null)
    {
        _options = options;
        _security = security;
        _platform = platform ?? new PlatformOptions();
        _logger = logger;
        _seedSteps = seedSteps?.ToArray() ?? [];
    }

    public async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        if (!IsReady || _source is null) throw new InvalidOperationException("MySQL 尚未初始化完成，请稍后重试。");
        return await _source.OpenConnectionAsync(cancellationToken);
    }

    public async Task<string> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!IsReady) return "unavailable";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);
        return "ready";
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _options.Validate();
            var master = _options.BuildConnectionString(includeDatabase: false);
            await using (var connection = new MySqlConnection(master))
            {
                await connection.OpenAsync(cancellationToken);
                await using var create = new MySqlCommand(
                    $"CREATE DATABASE IF NOT EXISTS `{_options.Database}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", connection);
                await create.ExecuteNonQueryAsync(cancellationToken);
            }

            _source?.Dispose();
            _source = new MySqlDataSource(_options.BuildConnectionString(includeDatabase: true));
            await using var db = _source.CreateConnection();
            await db.OpenAsync(cancellationToken);
            foreach (var sql in SchemaStatements)
            {
                await using var command = new MySqlCommand(sql, db);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await SeedAsync(db, cancellationToken);
            IsReady = true;
            LastError = null;
            _logger.LogInformation("MySQL platform database ready: {Host}:{Port}/{Database}", _options.Host, _options.Port, _options.Database);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            IsReady = false;
            LastError = ex.Message;
            _logger.LogError(ex, "MySQL platform initialization failed");
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task SeedAsync(MySqlConnection db, CancellationToken cancellationToken)
    {
        var roles = new[]
        {
            (PlatformRoles.SuperAdmin, "超级管理员", PermissionCatalog.SuperAdminPermissions),
            (PlatformRoles.Engineer, "运维工程师", PermissionCatalog.EngineerPermissions),
            (PlatformRoles.Viewer, "客户视图", PermissionCatalog.ViewerPermissions)
        };
        foreach (var (id, label, permissions) in roles)
        {
            await using var command = new MySqlCommand("""
                INSERT INTO roles (id, label, permissions, created_at, updated_at)
                VALUES (@id, @label, @permissions, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE label = VALUES(label), permissions = VALUES(permissions), updated_at = UTC_TIMESTAMP(6)
                """, db);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@label", label);
            command.Parameters.AddWithValue("@permissions", JsonSerializer.Serialize(permissions));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await SeedAdminAsync(db, cancellationToken);

        await using var dashboard = new MySqlCommand("""
            INSERT IGNORE INTO dashboard_configs
            (id, title, refresh_seconds, task_target, task_rate_target, cell_target, panels_json, updated_by, updated_at)
            VALUES ('default', 'WCS 数字孪生 · 任务库位报警', 2, 1600, 98.0, 85.0, @panels, 'system', UTC_TIMESTAMP(6))
            """, db);
        dashboard.Parameters.AddWithValue("@panels", DashboardDefaults.PanelsJson);
        await dashboard.ExecuteNonQueryAsync(cancellationToken);

        // 默认项目承接现有单项目行为:三维/看板/设备/模拟器功能点全开。
        await using var project = new MySqlCommand("""
            INSERT IGNORE INTO projects
            (id, code, name, customer, template, features_json, theme_json, active, created_at, updated_at)
            VALUES (@id, 'default', 'WCS 数字孪生', '', 'asrs-standard@1', @features, NULL, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            """, db);
        project.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        project.Parameters.AddWithValue("@features", JsonSerializer.Serialize(ProjectFeatures.Defaults));
        await project.ExecuteNonQueryAsync(cancellationToken);

        // 默认项目承接现有现场结构:两层单库区,与内置布局一致。
        await using var model = new MySqlCommand("""
            INSERT IGNORE INTO project_models (code, model_json, updated_by, updated_at)
            VALUES ('default', @model, 'system', UTC_TIMESTAMP(6))
            """, db);
        model.Parameters.AddWithValue("@model", """
            {"floors":[{"level":1,"name":"一层"},{"level":2,"name":"二层"}],
             "zones":[{"key":"main","name":"主库区","floors":[1,2],"description":"5 巷道 · 共用 TC01–TC05"}]}
            """);
        await model.ExecuteNonQueryAsync(cancellationToken);

        foreach (var step in _seedSteps)
            await step.SeedAsync(db, cancellationToken);
    }

    private async Task SeedAdminAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        // 已初始化的库不依赖引导口令，也不重置或重新启用已有账号。
        await using (var existing = new MySqlCommand("""
            SELECT 1 FROM users WHERE username = 'sa' OR (enabled = 1 AND role = @role) LIMIT 1
            """, connection))
        {
            existing.Parameters.AddWithValue("@role", PlatformRoles.SuperAdmin);
            if (await existing.ExecuteScalarAsync(cancellationToken) is not null) return;
        }

        var password = _security.BootstrapAdminPassword;
        if (_platform.IsWorkbench && string.IsNullOrWhiteSpace(password))
            password = "0000";
        if (string.IsNullOrWhiteSpace(password) || password.Length < 4 || (!_platform.IsWorkbench && password == "0000"))
            throw new InvalidOperationException("首次初始化 Runtime 数据库需要通过 Security__BootstrapAdminPassword 设置非默认管理员密码。");

        await using var command = new MySqlCommand("""
            INSERT IGNORE INTO users (id, username, display_name, password_hash, role, enabled, created_at, updated_at)
            VALUES (@id, 'sa', '超级管理员', @password, @role, 1, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            """, connection);
        command.Parameters.AddWithValue("@role", PlatformRoles.SuperAdmin);
        command.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("@password", PasswordHasher.Hash(password));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static readonly string[] SchemaStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS schema_migrations (
          id VARCHAR(64) NOT NULL PRIMARY KEY,
          applied_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS roles (
          id VARCHAR(32) NOT NULL PRIMARY KEY,
          label VARCHAR(40) NOT NULL,
          permissions LONGTEXT NOT NULL,
          created_at DATETIME(6) NOT NULL,
          updated_at DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS users (
          id CHAR(36) NOT NULL PRIMARY KEY,
          username VARCHAR(32) NOT NULL UNIQUE,
          display_name VARCHAR(40) NOT NULL,
          password_hash VARCHAR(255) NOT NULL,
          role VARCHAR(32) NOT NULL,
          enabled TINYINT(1) NOT NULL DEFAULT 1,
          last_login_at DATETIME(6) NULL,
          created_at DATETIME(6) NOT NULL,
          updated_at DATETIME(6) NOT NULL,
          CONSTRAINT fk_users_role FOREIGN KEY (role) REFERENCES roles(id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS auth_sessions (
          id CHAR(36) NOT NULL PRIMARY KEY,
          user_id CHAR(36) NOT NULL,
          token_hash CHAR(64) NOT NULL UNIQUE,
          expires_at DATETIME(6) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          last_seen_at DATETIME(6) NULL,
          revoked_at DATETIME(6) NULL,
          INDEX ix_auth_sessions_user (user_id),
          INDEX ix_auth_sessions_expiry (expires_at),
          CONSTRAINT fk_auth_sessions_user FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS dashboard_configs (
          id VARCHAR(40) NOT NULL PRIMARY KEY,
          title VARCHAR(60) NOT NULL,
          refresh_seconds INT NOT NULL,
          task_target INT NOT NULL,
          task_rate_target DECIMAL(5,1) NOT NULL,
          cell_target DECIMAL(5,1) NOT NULL,
          panels_json LONGTEXT NOT NULL,
          updated_by VARCHAR(32) NOT NULL,
          updated_at DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS audit_logs (
          id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          actor VARCHAR(32) NOT NULL,
          action VARCHAR(60) NOT NULL,
          target VARCHAR(80) NOT NULL DEFAULT '',
          detail LONGTEXT NULL,
          created_at DATETIME(6) NOT NULL,
          INDEX ix_audit_logs_time (created_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS projects (
          id CHAR(36) NOT NULL PRIMARY KEY,
          code VARCHAR(32) NOT NULL UNIQUE,
          name VARCHAR(60) NOT NULL,
          customer VARCHAR(60) NOT NULL DEFAULT '',
          template VARCHAR(64) NOT NULL DEFAULT '',
          features_json LONGTEXT NOT NULL,
          theme_json LONGTEXT NULL,
          active TINYINT(1) NOT NULL DEFAULT 1,
          created_at DATETIME(6) NOT NULL,
          updated_at DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS project_models (
          code VARCHAR(32) NOT NULL PRIMARY KEY,
          model_json LONGTEXT NOT NULL,
          updated_by VARCHAR(32) NOT NULL,
          updated_at DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        // 建模资产:CAD/照片原件只登记元数据,文件落 data/projects/{code}/modeling/(不经静态路径)。
        """
        CREATE TABLE IF NOT EXISTS model_assets (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          kind VARCHAR(16) NOT NULL,
          display_name VARCHAR(120) NOT NULL,
          file_name VARCHAR(120) NOT NULL,
          size_bytes BIGINT NOT NULL,
          sha256 CHAR(64) NOT NULL,
          content_type VARCHAR(80) NOT NULL DEFAULT '',
          storage_path VARCHAR(300) NOT NULL,
          uploaded_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          INDEX ix_model_assets_project (project_code, created_at),
          INDEX ix_model_assets_hash (project_code, sha256)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        // 建模作业:attempt/租约/心跳字段保证"迟到结果不能覆盖有效结果"。
        """
        CREATE TABLE IF NOT EXISTS model_jobs (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          asset_id CHAR(36) NULL,
          kind VARCHAR(24) NOT NULL,
          status VARCHAR(24) NOT NULL,
          attempt INT NOT NULL DEFAULT 0,
          progress INT NOT NULL DEFAULT 0,
          stage VARCHAR(40) NOT NULL DEFAULT '',
          cancel_requested TINYINT(1) NOT NULL DEFAULT 0,
          lease_until DATETIME(6) NULL,
          worker VARCHAR(64) NULL,
          input_json LONGTEXT NULL,
          output_json LONGTEXT NULL,
          error_json LONGTEXT NULL,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          updated_at DATETIME(6) NOT NULL,
          INDEX ix_model_jobs_project_status (project_code, status, created_at),
          INDEX ix_model_jobs_lease (status, lease_until)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('001_platform_init', UTC_TIMESTAMP(6))",
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('002_projects', UTC_TIMESTAMP(6))",
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('003_project_models', UTC_TIMESTAMP(6))",
        // 场景版本:不可变文档 + 发布指针;变更集单独留痕,幂等键唯一。
        """
        CREATE TABLE IF NOT EXISTS model_scenes (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          version VARCHAR(64) NOT NULL,
          parent_version VARCHAR(64) NULL,
          status VARCHAR(16) NOT NULL,
          doc_json LONGTEXT NOT NULL,
          doc_hash CHAR(64) NOT NULL,
          object_count INT NOT NULL DEFAULT 0,
          source_job_id CHAR(36) NULL,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          published_at DATETIME(6) NULL,
          UNIQUE KEY uk_model_scenes_version (project_code, scene_id, version),
          INDEX ix_model_scenes_head (project_code, scene_id, created_at),
          INDEX ix_model_scenes_status (project_code, scene_id, status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS model_changesets (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          idempotency_key VARCHAR(128) NOT NULL,
          change_set_id VARCHAR(64) NOT NULL,
          base_version VARCHAR(64) NOT NULL,
          result_version VARCHAR(64) NULL,
          status VARCHAR(16) NOT NULL,
          report_json LONGTEXT NULL,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          UNIQUE KEY uk_model_changesets_key (project_code, scene_id, idempotency_key)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('004_modeling', UTC_TIMESTAMP(6))",
        // 设备绑定:一个场景对象一条绑定,业务编号在同一场景内唯一。
        """
        CREATE TABLE IF NOT EXISTS model_bindings (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          object_id VARCHAR(80) NOT NULL,
          business_code VARCHAR(40) NOT NULL,
          gateway_id VARCHAR(64) NULL,
          protocol VARCHAR(16) NOT NULL DEFAULT 'none',
          source_drawing_no VARCHAR(32) NULL,
          calibration_id VARCHAR(64) NULL,
          status VARCHAR(16) NOT NULL DEFAULT 'draft',
          notes VARCHAR(200) NOT NULL DEFAULT '',
          revision INT NOT NULL DEFAULT 1,
          updated_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          updated_at DATETIME(6) NOT NULL,
          UNIQUE KEY uk_model_bindings_object (project_code, scene_id, object_id),
          UNIQUE KEY uk_model_bindings_business (project_code, scene_id, business_code),
          INDEX ix_model_bindings_project (project_code, scene_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('005_scene_versions', UTC_TIMESTAMP(6))",
        // 照片标定(P4)与 AI 提案(P5):提案只能进入待审批,不能直接改版本。
        """
        CREATE TABLE IF NOT EXISTS photo_calibrations (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          scene_version VARCHAR(64) NOT NULL,
          photo_asset_id CHAR(36) NULL,
          status VARCHAR(16) NOT NULL,
          evidence_level VARCHAR(4) NOT NULL,
          calibration_json LONGTEXT NOT NULL,
          median_px DOUBLE NULL,
          p95_px DOUBLE NULL,
          world_median_mm DOUBLE NULL,
          sample_count INT NOT NULL DEFAULT 0,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          INDEX ix_photo_calibrations_scene (project_code, scene_id, scene_version)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS ai_proposals (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          base_version VARCHAR(64) NOT NULL,
          status VARCHAR(16) NOT NULL,
          provider VARCHAR(32) NOT NULL,
          model VARCHAR(64) NOT NULL DEFAULT '',
          changeset_json LONGTEXT NOT NULL,
          rationale LONGTEXT NULL,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          decided_by VARCHAR(32) NULL,
          decided_at DATETIME(6) NULL,
          result_version VARCHAR(64) NULL,
          error_json LONGTEXT NULL,
          INDEX ix_ai_proposals_scene (project_code, scene_id, status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('006_model_bindings', UTC_TIMESTAMP(6))",
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('007_photo_ai', UTC_TIMESTAMP(6))",
        """
        CREATE TABLE IF NOT EXISTS project_photo_configs (
          project_code VARCHAR(32) NOT NULL PRIMARY KEY,
          config_json LONGTEXT NOT NULL,
          updated_by VARCHAR(32) NOT NULL,
          updated_at DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        """
        CREATE TABLE IF NOT EXISTS photo_evidence (
          id CHAR(36) NOT NULL PRIMARY KEY,
          project_code VARCHAR(32) NOT NULL,
          calibration_id CHAR(36) NOT NULL,
          scene_id VARCHAR(64) NOT NULL,
          scene_version VARCHAR(64) NOT NULL,
          asset_id CHAR(36) NOT NULL,
          mode VARCHAR(16) NOT NULL,
          opacity DOUBLE NOT NULL,
          created_by VARCHAR(32) NOT NULL,
          created_at DATETIME(6) NOT NULL,
          INDEX ix_photo_evidence_calibration (project_code, calibration_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci
        """,
        "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('008_photo_workbench', UTC_TIMESTAMP(6))"
    ];
}

public static class DashboardDefaults
{
    public static readonly (string Id, string Label, int Order)[] Panels =
    [
        ("task-overview", "任务总览", 1),
        ("task-trend", "任务趋势", 2),
        ("task-type", "任务类型占比", 3),
        ("cell-heatmap", "库位占用矩阵", 4),
        ("alarm-list", "实时告警", 5),
        ("device-state", "设备运行状态", 6),
        ("cell-data", "库位数据", 7),
        ("alarm-data", "报警数据", 8),
        ("alarm-reasons", "报警成因排行", 9),
        ("capacity-pressure", "库容压力", 10)
    ];

    public static string PanelsJson => JsonSerializer.Serialize(Panels.Select(panel => new
    {
        id = panel.Id, label = panel.Label, visible = true, order = panel.Order
    }));
}

public sealed class PlatformDatabaseInitializer(PlatformDatabase database, ILogger<PlatformDatabaseInitializer> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && !database.IsReady)
        {
            try { await database.InitializeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
        if (!database.IsReady) logger.LogWarning("Gateway started without an initialized MySQL platform database.");
    }
}
