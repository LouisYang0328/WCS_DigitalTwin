namespace WcsGateway.Security;

public sealed record LoginRequest(string Username, string Password);
public sealed record PasswordRequest(string Password);
public sealed record UserStatusRequest(bool Enabled);
public sealed record CreateUserRequest(string Username, string DisplayName, string Password, string Role);

public sealed record UserResponse(
    string Id,
    string Username,
    string DisplayName,
    string Role,
    IReadOnlyList<string> Permissions);

public sealed record UserAdminResponse(
    string Id,
    string Username,
    string DisplayName,
    string Role,
    bool Enabled,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset CreatedAt);

public sealed record SessionLogin(UserResponse User, string Token, DateTimeOffset ExpiresAt);

/// <summary>面板指标绑定:label 展示名,metric 为快照路径(如 task.total),goal 为目标值或看板配置键。</summary>
public sealed record DashboardPanelMetric(string Label, string Metric, string? Unit = null, string? Goal = null);

/// <summary>
/// 看板面板配置。显示、布局和数据选项均可省略，升级前的 panels_json 可直接反序列化。
/// </summary>
public sealed record DashboardPanelRequest(
    string Id,
    string Label,
    bool Visible,
    int Order,
    string? Type = null,
    string? Chart = null,
    string? Caption = null,
    IReadOnlyList<DashboardPanelMetric>? Metrics = null,
    int? Span = null,
    string? Height = null,
    int? Days = null,
    int? Limit = null);

public sealed record DashboardConfigRequest(
    string Title,
    int RefreshSeconds,
    int TaskTarget,
    decimal TaskRateTarget,
    decimal CellTarget,
    IReadOnlyList<DashboardPanelRequest> Panels);

public sealed record DashboardConfigResponse(
    string Id,
    string Title,
    int RefreshSeconds,
    int TaskTarget,
    decimal TaskRateTarget,
    decimal CellTarget,
    IReadOnlyList<DashboardPanelRequest> Panels,
    DateTimeOffset UpdatedAt,
    string UpdatedBy);
