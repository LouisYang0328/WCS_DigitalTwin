using Microsoft.AspNetCore.Authentication;
using WcsGateway.Data;
using WcsGateway.Security;

namespace WcsGateway.Configuration;

public static class PlatformServices
{
    public static IServiceCollection AddPlatform(this IServiceCollection services, IConfiguration configuration)
    {
        var mysql = configuration.GetSection("MySql").Get<MySqlOptions>() ?? new MySqlOptions();
        mysql.Validate();
        var security = configuration.GetSection("Security").Get<SecurityOptions>() ?? new SecurityOptions();
        if (security.SessionHours is < 1 or > 720) throw new ArgumentException("登录会话时长范围为 1–720 小时。");
        if (string.IsNullOrWhiteSpace(security.CookieName)) throw new ArgumentException("登录 Cookie 名称不能为空。");
        var platform = configuration.GetSection("Platform").Get<PlatformOptions>() ?? new PlatformOptions();
        platform.Validate();

        services.AddSingleton(mysql);
        services.AddSingleton(security);
        services.AddSingleton(platform);
        services.AddSingleton<PlatformDatabase>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<DashboardConfigStore>();
        services.AddSingleton<ProjectStore>();
        services.AddHostedService<PlatformDatabaseInitializer>();
        services.AddAuthentication(SessionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, null);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(PlatformPolicies.Viewer, policy => policy.RequireRole(
                PlatformRoles.Viewer, PlatformRoles.Engineer, PlatformRoles.SuperAdmin));
            options.AddPolicy(PlatformPolicies.Engineer, policy => policy.RequireRole(
                PlatformRoles.Engineer, PlatformRoles.SuperAdmin));
            options.AddPolicy(PlatformPolicies.SuperAdmin, policy => policy.RequireRole(PlatformRoles.SuperAdmin));
            // 细粒度策略按登录下发的 perm 声明校验,角色调整权限后即时生效。
            options.AddPolicy(PlatformPolicies.Diagnostics, policy =>
                policy.RequireClaim("perm", PlatformPermissions.DiagnosticsRead));
            options.AddPolicy(PlatformPolicies.OpsConnect, policy =>
                policy.RequireClaim("perm", PlatformPermissions.OpsConnect));
            options.AddPolicy(PlatformPolicies.ManageConnections, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ManageConnections));
            options.AddPolicy(PlatformPolicies.ManageIntegrations, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ManageIntegrations));
            options.AddPolicy(PlatformPolicies.ManageDashboard, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ManageDashboard));
            options.AddPolicy(PlatformPolicies.ManageProjects, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ManageProjects));
            options.AddPolicy(PlatformPolicies.ModelImport, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ModelImport));
            options.AddPolicy(PlatformPolicies.ModelEdit, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ModelEdit));
            options.AddPolicy(PlatformPolicies.ModelPublish, policy =>
                policy.RequireClaim("perm", PlatformPermissions.ModelPublish));
            options.AddPolicy(PlatformPolicies.DevSimulator, policy =>
                policy.RequireClaim("perm", PlatformPermissions.DevSimulator));
        });
        return services;
    }
}
