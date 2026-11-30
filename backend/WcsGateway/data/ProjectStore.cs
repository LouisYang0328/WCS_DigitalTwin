using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MySqlConnector;
using WcsGateway.Security;

namespace WcsGateway.Data;

/// <summary>功能点元数据:名称、默认值、是否不可关闭、关联页面权限(供管理页与能力下发消费)。</summary>
public sealed record ProjectFeatureDefinition(string Key, string Label, bool Default, bool Locked,
    string? Permission);

/// <summary>
/// 项目功能点。控制项目级页面/能力开关,与角色权限、运行模式三方取交集后生效:
/// 功能点决定"这个项目有没有",权限决定"这个人能不能",模式决定"这个环境开不开"。
/// 注册表是唯一元数据来源:默认值与"不可关闭"约束都由 Catalog 派生,避免多处硬编码漂移。
/// </summary>
public static class ProjectFeatures
{
    public const string Twin = "twin";
    public const string Dashboard = "dashboard";
    public const string Devices = "devices";
    public const string Simulator = "simulator";
    /// <summary>CAD 建模:默认关闭,按项目开放在 Workbench 下的导入/编辑/发布能力。</summary>
    public const string Modeling = "modeling";

    public static readonly IReadOnlyList<ProjectFeatureDefinition> Catalog =
    [
        new(Twin, "三维现场", true, true, null),
        new(Dashboard, "数据看板", true, false, null),
        new(Devices, "设备连接", true, false, PlatformPermissions.ManageConnections),
        new(Simulator, "模拟 PLC", true, false, PlatformPermissions.DevSimulator),
        new(Modeling, "CAD 建模", false, false, PlatformPermissions.ModelImport)
    ];

    public static readonly string[] All = Catalog.Select(item => item.Key).ToArray();

    public static IReadOnlyDictionary<string, bool> Defaults =>
        Catalog.ToDictionary(item => item.Key, item => item.Default);
}

/// <summary>项目主题校验:当前只约束体积,具体键语义由前端按需消费。</summary>
public static class ProjectThemeValidator
{
    public const int MaxLength = 4000;

    public static JsonObject? Validate(JsonObject? theme)
    {
        if (theme is null) return null;
        if (theme.ToJsonString().Length > MaxLength)
            throw new ArgumentException($"主题配置过大(上限 {MaxLength} 字符)。");
        return theme;
    }
}

public sealed record ProjectSummary(string Id, string Code, string Name, string Customer, string Template, bool Active);

public sealed record ProjectRecord(string Id, string Code, string Name, string Customer, string Template,
    IReadOnlyDictionary<string, bool> Features, JsonObject? Theme, bool Active);

public sealed record ProjectPage(string Key, string Label, string Path, bool Custom = false);

public sealed record ProjectCreateRequest(string? Code, string? Name, string? Customer, string? Template,
    IReadOnlyDictionary<string, bool>? Features, JsonObject? Theme);

public sealed record ProjectUpdateRequest(string? Name, string? Customer, string? Template,
    IReadOnlyDictionary<string, bool>? Features, JsonObject? Theme, bool? Active);

/// <summary>
/// 项目注册表:项目 = 模板实例 + 定制覆盖。功能点与主题存 JSON,模板引用仅作记录,
/// 模板包机制(场景布局/点位模板/看板预置)在后续阶段接管。
/// </summary>
public sealed partial class ProjectStore(PlatformDatabase database, TemplateStore templates)
{
    public const string DefaultCode = "default";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>查询参数级别的项目编码规范化:空值回落默认项目,格式非法抛 400。</summary>
    public static string NormalizeCode(string? code)
    {
        code = string.IsNullOrWhiteSpace(code) ? DefaultCode : code.Trim().ToLowerInvariant();
        if (!CodePattern().IsMatch(code))
            throw new ArgumentException("项目编码格式无效(2–32 位小写字母、数字或横线)。");
        return code;
    }

    public async Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, code, name, customer, template, active
            FROM projects ORDER BY CASE code WHEN 'default' THEN 0 ELSE 1 END, created_at
            """, connection);
        var projects = new List<ProjectSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            projects.Add(new ProjectSummary(reader.GetGuid("id").ToString("D"), reader.GetString("code"),
                reader.GetString("name"), reader.GetString("customer"), reader.GetString("template"),
                reader.GetBoolean("active")));
        }
        return projects;
    }

    public async Task<ProjectRecord?> GetAsync(string code, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await GetAsync(connection, code, cancellationToken);
    }

    private static async Task<ProjectRecord?> GetAsync(MySqlConnection connection, string code,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            SELECT id, code, name, customer, template, features_json, theme_json, active
            FROM projects WHERE code = @code LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@code", code.Trim().ToLowerInvariant());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new ProjectRecord(reader.GetGuid("id").ToString("D"), reader.GetString("code"),
            reader.GetString("name"), reader.GetString("customer"), reader.GetString("template"),
            ParseFeatures(reader.GetString("features_json")), ParseTheme(reader, reader.GetOrdinal("theme_json")),
            reader.GetBoolean("active"));
    }

    public async Task<ProjectRecord> CreateAsync(ProjectCreateRequest request, string actor,
        CancellationToken cancellationToken = default)
    {
        var code = ValidateCode(request.Code);
        var name = ValidateName(request.Name);
        var customer = ValidateCustomer(request.Customer);
        var template = ValidateTemplate(request.Template);
        var manifest = templates.Get(template);
        if (!string.IsNullOrEmpty(template) && manifest is null)
            throw new ArgumentException($"模板 {template} 不存在,可用:{string.Join(", ", templates.List().Select(item => item.Code))}。");
        // 功能点三层合并:平台默认 < 模板默认 < 项目请求;主题同理,项目未给时用模板默认。
        var features = ValidateFeatures(request.Features, manifest?.Features);
        var theme = ProjectThemeValidator.Validate(request.Theme ?? manifest?.Theme);
        // 模板建模结构(楼层+库区)在注册项目时一并落地,新项目开箱即带结构。
        var templateModel = manifest?.Model is null ? null : ProjectModelValidator.Validate(manifest.Model);
        var preset = manifest?.Dashboard;
        var presetPanels = preset?.Panels is { Count: > 0 } panels
            ? JsonSerializer.Serialize(panels, JsonOptions) : DashboardDefaults.PanelsJson;
        var id = Guid.NewGuid().ToString("D");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var command = new MySqlCommand("""
                INSERT INTO projects (id, code, name, customer, template, features_json, theme_json, active, created_at, updated_at)
                VALUES (@id, @code, @name, @customer, @template, @features, @theme, 1, @now, @now)
                """, connection, transaction);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@code", code);
            command.Parameters.AddWithValue("@name", name);
            command.Parameters.AddWithValue("@customer", customer);
            command.Parameters.AddWithValue("@template", template);
            command.Parameters.AddWithValue("@features", JsonSerializer.Serialize(features, JsonOptions));
            command.Parameters.AddWithValue("@theme", theme is null ? DBNull.Value : theme.ToJsonString());
            command.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number is 1062)
        {
            throw new ArgumentException("项目编码已存在。");
        }
        await AuditAsync(connection, actor, "project.create", code, $"name={name};template={template}", cancellationToken,
            transaction);
        // 看板按项目隔离:注册项目即种子一行看板配置,行 id 即项目编码;模板可提供看板预置。
        await using (var dashboard = new MySqlCommand("""
            INSERT IGNORE INTO dashboard_configs
            (id, title, refresh_seconds, task_target, task_rate_target, cell_target, panels_json, updated_by, updated_at)
            VALUES (@code, @title, @refresh, @taskTarget, @taskRate, @cellTarget, @panels, 'system', UTC_TIMESTAMP(6))
            """, connection, transaction))
        {
            dashboard.Parameters.AddWithValue("@code", code);
            dashboard.Parameters.AddWithValue("@title", preset?.Title ?? $"{name} · 任务库位报警");
            dashboard.Parameters.AddWithValue("@refresh", preset?.RefreshSeconds ?? 2);
            dashboard.Parameters.AddWithValue("@taskTarget", preset?.TaskTarget ?? 1600);
            dashboard.Parameters.AddWithValue("@taskRate", preset?.TaskRateTarget ?? 98.0m);
            dashboard.Parameters.AddWithValue("@cellTarget", preset?.CellTarget ?? 85.0m);
            dashboard.Parameters.AddWithValue("@panels", presetPanels);
            await dashboard.ExecuteNonQueryAsync(cancellationToken);
        }
        // 与项目注册、看板和审计一起提交，避免留下半初始化的项目。
        if (templateModel is not null)
        {
            await using var model = new MySqlCommand("""
                INSERT INTO project_models (code, model_json, updated_by, updated_at)
                VALUES (@code, @model, @actor, UTC_TIMESTAMP(6))
                """, connection, transaction);
            model.Parameters.AddWithValue("@code", code);
            model.Parameters.AddWithValue("@model", ProjectModelValidator.ToJson(templateModel).ToJsonString());
            model.Parameters.AddWithValue("@actor", actor);
            await model.ExecuteNonQueryAsync(cancellationToken);
            await AuditAsync(connection, actor, "project.model", code,
                $"source=template;floors={templateModel.Floors.Count};zones={templateModel.Zones.Count}",
                cancellationToken, transaction);
        }
        await transaction.CommitAsync(cancellationToken);
        return (await GetAsync(connection, code, cancellationToken))!;
    }

    public async Task<ProjectRecord?> UpdateAsync(string code, ProjectUpdateRequest request, string actor,
        CancellationToken cancellationToken = default)
    {
        code = code.Trim().ToLowerInvariant();
        var existing = await GetAsync(code, cancellationToken);
        if (existing is null) return null;
        if (request.Active == false && code == DefaultCode)
            throw new ArgumentException("默认项目不能停用,站点需要一个落地项目。");
        var name = request.Name is null ? existing.Name : ValidateName(request.Name);
        var customer = request.Customer is null ? existing.Customer : ValidateCustomer(request.Customer);
        var template = request.Template is null ? existing.Template : ValidateTemplate(request.Template);
        var features = request.Features is null ? existing.Features : ValidateFeatures(request.Features);
        var theme = request.Theme is null ? existing.Theme : ProjectThemeValidator.Validate(request.Theme);
        var active = request.Active ?? existing.Active;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE projects
            SET name = @name, customer = @customer, template = @template,
                features_json = @features, theme_json = @theme, active = @active, updated_at = @now
            WHERE code = @code
            """, connection);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@customer", customer);
        command.Parameters.AddWithValue("@template", template);
        command.Parameters.AddWithValue("@features", JsonSerializer.Serialize(features, JsonOptions));
        command.Parameters.AddWithValue("@theme", theme is null ? DBNull.Value : theme.ToJsonString());
        command.Parameters.AddWithValue("@active", active);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@code", code);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, actor, "project.update", code,
            $"active={active};features={string.Join(',', features.Where(pair => pair.Value).Select(pair => pair.Key))}",
            cancellationToken);
        return await GetAsync(connection, code, cancellationToken);
    }

    /// <summary>项目建模结构(楼层+库区)。缺行回落空结构,由调用方决定默认展示。</summary>
    public async Task<ProjectModelConfig> GetModelAsync(string code, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT model_json FROM project_models WHERE code = @code LIMIT 1", connection);
        command.Parameters.AddWithValue("@code", code.Trim().ToLowerInvariant());
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        return ProjectModelValidator.Parse(json);
    }

    public async Task<ProjectModelConfig> SaveModelAsync(string code, ProjectModelConfig model, string actor,
        CancellationToken cancellationToken = default)
    {
        code = code.Trim().ToLowerInvariant();
        var json = ProjectModelValidator.ToJson(model).ToJsonString();
        if (json.Length > ProjectModelValidator.MaxJsonLength)
            throw new ArgumentException($"项目模型过大(上限 {ProjectModelValidator.MaxJsonLength} 字符)。");
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            INSERT INTO project_models (code, model_json, updated_by, updated_at)
            VALUES (@code, @model, @actor, UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE model_json = VALUES(model_json),
                updated_by = VALUES(updated_by), updated_at = UTC_TIMESTAMP(6)
            """, connection);
        command.Parameters.AddWithValue("@code", code);
        command.Parameters.AddWithValue("@model", json);
        command.Parameters.AddWithValue("@actor", actor);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, actor, "project.model", code,
            $"floors={model.Floors.Count};zones={model.Zones.Count}", cancellationToken);
        return model;
    }

    private static IReadOnlyDictionary<string, bool> ParseFeatures(string json)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, bool>>(json, JsonOptions);
            if (values is { Count: > 0 }) return values;
        }
        catch (JsonException) { }
        return ProjectFeatures.Defaults;
    }

    private static JsonObject? ParseTheme(MySqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : JsonNode.Parse(reader.GetString(ordinal)) as JsonObject;

    private static string ValidateCode(string? code)
    {
        code = (code ?? "").Trim().ToLowerInvariant();
        if (!CodePattern().IsMatch(code))
            throw new ArgumentException("项目编码需为 2–32 位小写字母、数字或横线,以字母或数字开头。");
        return code;
    }

    private static string ValidateName(string? name)
    {
        name = name?.Trim() ?? "";
        if (name.Length is < 2 or > 60) throw new ArgumentException("项目名称需为 2–60 个字符。");
        return name;
    }

    private static string ValidateCustomer(string? customer)
    {
        customer = customer?.Trim() ?? "";
        if (customer.Length > 60) throw new ArgumentException("客户名称最多 60 个字符。");
        return customer;
    }

    private static string ValidateTemplate(string? template)
    {
        template = template?.Trim() ?? "";
        if (template.Length > 64 || template.Any(c => !char.IsLetterOrDigit(c) && c is not ('@' or '.' or '_' or '-')))
            throw new ArgumentException("模板标识最多 64 个字符,仅限字母、数字、@ . _ -。");
        return template;
    }

    private static IReadOnlyDictionary<string, bool> ValidateFeatures(IReadOnlyDictionary<string, bool>? features,
        IReadOnlyDictionary<string, bool>? templateDefaults = null)
    {
        var merged = new Dictionary<string, bool>(ProjectFeatures.Defaults);
        if (templateDefaults is not null)
            foreach (var (key, value) in templateDefaults) merged[key] = value;
        if (features is not null)
        {
            foreach (var (key, value) in features)
            {
                if (!ProjectFeatures.All.Contains(key))
                    throw new ArgumentException($"未知功能点 {key};可用:{string.Join(", ", ProjectFeatures.All)}。");
                merged[key] = value;
            }
        }
        // 不可关闭约束由注册表声明,避免在代码里单独硬编码某几个功能点。
        var lockedOff = ProjectFeatures.Catalog.FirstOrDefault(item => item.Locked && !merged[item.Key]);
        if (lockedOff is not null) throw new ArgumentException($"{lockedOff.Label}是项目落地页,不能关闭。");
        return merged;
    }

    private static async Task AuditAsync(MySqlConnection connection, string actor, string action, string target,
        string? detail, CancellationToken cancellationToken, MySqlTransaction? transaction = null)
    {
        await using var command = new MySqlCommand("""
            INSERT INTO audit_logs (actor, action, target, detail, created_at)
            VALUES (@actor, @action, @target, @detail, @now)
            """, connection, transaction);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@action", action);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@detail", detail ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$")]
    private static partial Regex CodePattern();
}
