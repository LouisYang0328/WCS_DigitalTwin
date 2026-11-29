namespace WcsGateway.Data;

/// <summary>
/// 平台权限标识。view:* 面向客户只读能力,diagnostics/ops/manage:* 面向运维,
/// dev:* 面向开发工作台(仅在 Workbench 运行模式下由端点门禁实际放行)。
/// </summary>
public static class PlatformPermissions
{
    public const string ViewTwin = "view:twin";
    public const string ViewDashboard = "view:dashboard";
    public const string DiagnosticsRead = "diagnostics:read";
    public const string OpsConnect = "ops:connect";
    public const string ManageConnections = "manage:connections";
    public const string ManageIntegrations = "manage:integrations";
    public const string ManageDashboard = "manage:dashboard";
    public const string ManageUsers = "manage:users";
    public const string ManageProjects = "manage:projects";
    /// <summary>CAD 建模:导入资产(上传 DXF/照片)、编辑草稿、发布运行版本。</summary>
    public const string ModelImport = "model:import";
    public const string ModelEdit = "model:edit";
    public const string ModelPublish = "model:publish";
    public const string DevSimulator = "dev:simulator";
    public const string DevRawBytes = "dev:rawbytes";
    public const string DevProfiles = "dev:profiles";
    public const string DevConfigIo = "dev:config-io";

    public static readonly string[] All =
    [
        ViewTwin, ViewDashboard, DiagnosticsRead, OpsConnect,
        ManageConnections, ManageIntegrations, ManageDashboard, ManageUsers, ManageProjects,
        ModelImport, ModelEdit, ModelPublish,
        DevSimulator, DevRawBytes, DevProfiles, DevConfigIo
    ];
}

/// <summary>
/// 角色到权限的唯一映射来源。登录解析、会话下发、数据库种子统一走这里,
/// 避免多处硬编码 switch 漂移;数据库 roles.permissions 被人工调整后仍以
/// 登录时读到的 JSON 为准,本目录只是兜底与种子。
/// </summary>
public static class PermissionCatalog
{
    public static readonly IReadOnlyList<string> ViewerPermissions =
        [PlatformPermissions.ViewTwin, PlatformPermissions.ViewDashboard];

    public static readonly IReadOnlyList<string> EngineerPermissions =
    [
        PlatformPermissions.ViewTwin,
        PlatformPermissions.ViewDashboard,
        PlatformPermissions.DiagnosticsRead,
        PlatformPermissions.OpsConnect,
        PlatformPermissions.ManageConnections,
        PlatformPermissions.ManageIntegrations,
        PlatformPermissions.ManageDashboard,
        PlatformPermissions.ManageProjects,
        PlatformPermissions.ModelImport,
        PlatformPermissions.ModelEdit,
        PlatformPermissions.ModelPublish,
        PlatformPermissions.DevSimulator,
        PlatformPermissions.DevRawBytes,
        PlatformPermissions.DevProfiles,
        PlatformPermissions.DevConfigIo
    ];

    public static readonly IReadOnlyList<string> SuperAdminPermissions =
        [.. EngineerPermissions, PlatformPermissions.ManageUsers];

    public static IReadOnlyList<string> ForRole(string role) => role switch
    {
        PlatformRoles.SuperAdmin => SuperAdminPermissions,
        PlatformRoles.Engineer => EngineerPermissions,
        _ => ViewerPermissions
    };
}
