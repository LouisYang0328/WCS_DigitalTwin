using System.Text.Json;
using MySqlConnector;
using WcsGateway.Security;

namespace WcsGateway.Data;

public sealed class DashboardConfigStore(PlatformDatabase database)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // 看板按项目隔离:行 id 即项目编码。项目注册时由 ProjectStore 种子;缺失时按默认模板自愈,
    // 保证旧库升级或手工建项目后看板仍可用。
    public async Task<DashboardConfigResponse> GetAsync(string project, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await EnsureSeededAsync(connection, project, cancellationToken);
        return await ReadAsync(connection, project, cancellationToken);
    }

    private static async Task<DashboardConfigResponse> ReadAsync(MySqlConnection connection, string project,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            SELECT id, title, refresh_seconds, task_target, task_rate_target, cell_target, panels_json, updated_by, updated_at
            FROM dashboard_configs WHERE id = @id LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@id", project);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("看板默认配置不存在，请重新执行数据库初始化。");
        var panels = JsonSerializer.Deserialize<DashboardPanelRequest[]>(reader.GetString("panels_json"), JsonOptions)
            ?? throw new InvalidOperationException("看板面板配置格式无效。");
        return new DashboardConfigResponse(
            reader.GetString("id"), reader.GetString("title"), reader.GetInt32("refresh_seconds"),
            reader.GetInt32("task_target"), reader.GetDecimal("task_rate_target"), reader.GetDecimal("cell_target"),
            panels, ToUtc(reader.GetDateTime(reader.GetOrdinal("updated_at"))), reader.GetString("updated_by"));
    }

    public async Task<DashboardConfigResponse> SaveAsync(DashboardConfigRequest request, string username,
        string project, CancellationToken cancellationToken = default)
    {
        var normalized = Validate(request);
        await using var connection = await database.OpenAsync(cancellationToken);
        await EnsureSeededAsync(connection, project, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE dashboard_configs
            SET title = @title, refresh_seconds = @refresh, task_target = @taskTarget,
                task_rate_target = @taskRate, cell_target = @cellTarget, panels_json = @panels,
                updated_by = @updatedBy, updated_at = @now
            WHERE id = @id
            """, connection, (MySqlTransaction)transaction);
        command.Parameters.AddWithValue("@id", project);
        command.Parameters.AddWithValue("@title", normalized.Title);
        command.Parameters.AddWithValue("@refresh", normalized.RefreshSeconds);
        command.Parameters.AddWithValue("@taskTarget", normalized.TaskTarget);
        command.Parameters.AddWithValue("@taskRate", normalized.TaskRateTarget);
        command.Parameters.AddWithValue("@cellTarget", normalized.CellTarget);
        command.Parameters.AddWithValue("@panels", JsonSerializer.Serialize(normalized.Panels, JsonOptions));
        command.Parameters.AddWithValue("@updatedBy", username);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("项目看板配置不存在,请重新执行数据库初始化。");

        await using var audit = new MySqlCommand("""
            INSERT INTO audit_logs (actor, action, target, detail, created_at)
            VALUES (@actor, 'dashboard.config.save', @project, @detail, @now)
            """, connection, (MySqlTransaction)transaction);
        audit.Parameters.AddWithValue("@actor", username);
        audit.Parameters.AddWithValue("@project", project);
        audit.Parameters.AddWithValue("@detail", $"refresh={normalized.RefreshSeconds}s;visible={normalized.Panels.Count(panel => panel.Visible)}");
        audit.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await audit.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ReadAsync(connection, project, cancellationToken);
    }

    private static async Task EnsureSeededAsync(MySqlConnection connection, string project,
        CancellationToken cancellationToken)
    {
        await using var seed = new MySqlCommand("""
            INSERT IGNORE INTO dashboard_configs
            (id, title, refresh_seconds, task_target, task_rate_target, cell_target, panels_json, updated_by, updated_at)
            VALUES (@id, 'WCS 数字孪生 · 任务库位报警', 2, 1600, 98.0, 85.0, @panels, 'system', UTC_TIMESTAMP(6))
            """, connection);
        seed.Parameters.AddWithValue("@id", project);
        seed.Parameters.AddWithValue("@panels", DashboardDefaults.PanelsJson);
        await seed.ExecuteNonQueryAsync(cancellationToken);
    }

    // 面板类型/图表类型白名单:前端按 type 选择渲染器,配置错值直接 400 而不是静默降级。
    private static readonly string[] PanelTypes = ["kpi-group", "chart", "table", "list", "ring"];
    private static readonly string[] PanelCharts = ["line", "bar", "pie", "ring", "heatmap", "scatter", "stacked"];
    private static readonly System.Text.RegularExpressions.Regex MetricPath =
        new("^[A-Za-z][A-Za-z0-9]*(?:\\.[A-Za-z][A-Za-z0-9]*)+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static DashboardConfigRequest Validate(DashboardConfigRequest request)
    {
        var title = request.Title?.Trim() ?? "";
        if (title.Length is < 2 or > 60) throw new ArgumentException("看板标题需为 2–60 个字符。");
        if (request.RefreshSeconds is < 1 or > 300) throw new ArgumentException("刷新周期范围为 1–300 秒。");
        if (request.TaskTarget is < 1 or > 10_000_000) throw new ArgumentException("今日任务目标范围为 1–10000000。");
        if (request.TaskRateTarget is < 0 or > 100 || request.CellTarget is < 0 or > 100)
            throw new ArgumentException("完成率与库位目标范围为 0–100%。");
        if (request.Panels is null || request.Panels.Count is < 1 or > 24)
            throw new ArgumentException("看板面板数量为 1–24 个。");

        // 面板集合由模板预置/项目配置定义,这里只做结构校验:标识唯一、顺序唯一、至少一个可见。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var panels = new List<DashboardPanelRequest>(request.Panels.Count);
        foreach (var panel in request.Panels)
        {
            var id = panel.Id?.Trim() ?? "";
            var label = panel.Label?.Trim() ?? "";
            if (id.Length is < 1 or > 40 || !seen.Add(id)) throw new ArgumentException("看板面板标识缺失或重复。");
            if (label.Length is < 1 or > 40) throw new ArgumentException($"面板 {id} 的名称需为 1–40 个字符。");
            if (panel.Order is < 1 or > 24) throw new ArgumentException("面板顺序需为 1–24。");

            var type = panel.Type?.Trim();
            if (!string.IsNullOrEmpty(type) && !PanelTypes.Contains(type, StringComparer.Ordinal))
                throw new ArgumentException($"面板 {id} 的类型无效,可选:{string.Join(" / ", PanelTypes)}。");
            var chart = panel.Chart?.Trim();
            if (!string.IsNullOrEmpty(chart) && !PanelCharts.Contains(chart, StringComparer.Ordinal))
                throw new ArgumentException($"面板 {id} 的图表类型无效,可选:{string.Join(" / ", PanelCharts)}。");
            var caption = panel.Caption?.Trim();
            if (caption is { Length: > 80 }) throw new ArgumentException($"面板 {id} 的说明不超过 80 个字符。");
            var metrics = ValidateMetrics(id, panel.Metrics);
            var height = panel.Height?.Trim();
            if (panel.Span is not (null or 3 or 4 or 6 or 8 or 12))
                throw new ArgumentException($"面板 {id} 的宽度须为 3、4、6、8 或 12 列。");
            if (height is not (null or "compact" or "standard" or "tall"))
                throw new ArgumentException($"面板 {id} 的高度须为紧凑、标准或加高。");
            if (panel.Days is not null && (id is not ("task-trend" or "alarm-data") || panel.Days is not (3 or 5 or 7)))
                throw new ArgumentException($"面板 {id} 不支持该天数，任务趋势和报警数据可选 3、5 或 7 天。");
            if (panel.Limit is not null && (id is not ("alarm-list" or "alarm-reasons") || panel.Limit is not (3 or 5 or 8)))
                throw new ArgumentException($"面板 {id} 不支持该条数，实时告警和报警成因可选 3、5 或 8 条。");

            panels.Add(new DashboardPanelRequest(id, label, panel.Visible, panel.Order,
                string.IsNullOrEmpty(type) ? null : type,
                string.IsNullOrEmpty(chart) ? null : chart,
                string.IsNullOrEmpty(caption) ? null : caption,
                metrics, panel.Span, height, panel.Days, panel.Limit));
        }
        if (panels.Select(panel => panel.Order).Distinct().Count() != panels.Count)
            throw new ArgumentException("面板顺序不能重复。");
        if (!panels.Any(panel => panel.Visible)) throw new ArgumentException("至少保留一个可见面板。");
        return new DashboardConfigRequest(title, request.RefreshSeconds, request.TaskTarget,
            Math.Round(request.TaskRateTarget, 1), Math.Round(request.CellTarget, 1),
            panels.OrderBy(panel => panel.Order).ToArray());
    }

    private static IReadOnlyList<DashboardPanelMetric>? ValidateMetrics(string panelId,
        IReadOnlyList<DashboardPanelMetric>? metrics)
    {
        if (metrics is null || metrics.Count == 0) return null;
        if (metrics.Count > 6) throw new ArgumentException($"面板 {panelId} 的指标最多 6 个。");
        var result = new List<DashboardPanelMetric>(metrics.Count);
        foreach (var metric in metrics)
        {
            var label = metric.Label?.Trim() ?? "";
            var key = metric.Metric?.Trim() ?? "";
            if (label.Length is < 1 or > 20)
                throw new ArgumentException($"面板 {panelId} 的指标名称需为 1–20 个字符。");
            if (!MetricPath.IsMatch(key))
                throw new ArgumentException($"面板 {panelId} 的指标路径无效(示例:task.total)。");
            var unit = metric.Unit?.Trim();
            if (unit is { Length: > 8 }) throw new ArgumentException($"面板 {panelId} 的指标单位不超过 8 个字符。");
            var goal = metric.Goal?.Trim();
            if (goal is { Length: > 32 }) throw new ArgumentException($"面板 {panelId} 的指标目标不超过 32 个字符。");
            result.Add(new DashboardPanelMetric(label, key,
                string.IsNullOrEmpty(unit) ? null : unit,
                string.IsNullOrEmpty(goal) ? null : goal));
        }
        return result;
    }

    private static DateTimeOffset ToUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
