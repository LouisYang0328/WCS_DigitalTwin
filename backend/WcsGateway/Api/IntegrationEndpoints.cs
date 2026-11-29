using Microsoft.AspNetCore.Http;
using WcsGateway.Configuration;
using WcsGateway.Data;

namespace WcsGateway.Api;

/// <summary>
/// 集成互联:数据库(MySQL/SQL Server/Oracle)与 Redis 连接的目标管理。
/// 列表/详情永不下发密码;配置变更与 PLC 连接同约束,仅 Workbench 模式放行;
/// 连通性测试只探测不改配置,两种模式都可用,便于现场即配即测。
/// </summary>
public static class IntegrationEndpoints
{
    public static IEndpointRouteBuilder MapIntegrationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/integrations")
            .RequireAuthorization(PlatformPolicies.ManageIntegrations);

        group.MapGet("", (HttpContext context, ProjectIntegrationStores stores) =>
            Results.Ok(stores.For(Project(context)).List().Select(IntegrationSummary.From)));

        group.MapGet("/types", () => Results.Ok(IntegrationTypes.All.Select(type => new
        {
            id = type,
            label = IntegrationTypes.Label(type),
            defaultPort = IntegrationTypes.DefaultPort(type),
            requiresDatabase = IntegrationTypes.RequiresDatabase(type),
            supportsCatalog = IntegrationTypes.SupportsCatalog(type)
        })));

        var manage = endpoints.MapGroup("/api/integrations")
            .RequireAuthorization(PlatformPolicies.ManageIntegrations)
            .RequireWorkbench();

        manage.MapPost("", (IntegrationRequest request, HttpContext context, ProjectIntegrationStores stores) =>
        {
            var config = IntegrationRequestValidator.Validate(request, $"it-{Guid.NewGuid():N}");
            var saved = stores.For(Project(context)).Add(config);
            return Results.Created($"/api/integrations/{saved.Id}", IntegrationSummary.From(saved));
        });

        manage.MapPut("/{id}", (string id, IntegrationRequest request, HttpContext context,
            ProjectIntegrationStores stores) =>
        {
            var store = stores.For(Project(context));
            var existing = store.Find(id);
            if (existing is null) return Results.NotFound(new { detail = "集成连接不存在。" });
            // 密码留空保留原值;显式传空字符串以外的值即更新。
            var candidate = IntegrationRequestValidator.Validate(request, id,
                string.IsNullOrEmpty(request.Password) ? existing.Password : null);
            var saved = store.Update(id, _ => candidate)!;
            return Results.Ok(IntegrationSummary.From(saved));
        });

        manage.MapDelete("/{id}", (string id, HttpContext context, ProjectIntegrationStores stores) =>
            stores.For(Project(context)).Remove(id)
                ? Results.NoContent()
                : Results.NotFound(new { detail = "集成连接不存在。" }));

        // 连通性测试:对已保存配置按其存储的密码测试;草稿测试用于新增前自检,
        // 草稿请求必须显式带密码(不会从存储取)。
        group.MapPost("/{id}/test", async (string id, HttpContext context,
            ProjectIntegrationStores stores, IntegrationTester tester, CancellationToken cancellationToken) =>
        {
            var config = stores.For(Project(context)).Find(id);
            if (config is null) return Results.NotFound(new { detail = "集成连接不存在。" });
            return Results.Ok(await tester.TestAsync(config, cancellationToken));
        });

        group.MapPost("/test", async (IntegrationRequest request,
            IntegrationTester tester, CancellationToken cancellationToken) =>
        {
            var config = IntegrationRequestValidator.Validate(request, "draft");
            return Results.Ok(await tester.TestAsync(config, cancellationToken));
        });

        // 连接后枚举数据库/服务名列表,供"数据库名"字段下拉选择:只读元数据、不改配置。
        // 草稿请求必须显式带密码;编辑态留空密码时用已保存的密码,避免为了看列表先重输密码。
        group.MapPost("/databases", async (IntegrationRequest request,
            IntegrationDatabaseCatalog catalog, CancellationToken cancellationToken) =>
        {
            var config = IntegrationRequestValidator.ValidateCatalog(request);
            return Results.Ok(await catalog.ListAsync(config, cancellationToken));
        });

        group.MapPost("/{id}/databases", async (string id, IntegrationRequest request, HttpContext context,
            ProjectIntegrationStores stores, IntegrationDatabaseCatalog catalog, CancellationToken cancellationToken) =>
        {
            var config = stores.For(Project(context)).Find(id);
            if (config is null) return Results.NotFound(new { detail = "集成连接不存在。" });
            // 表单里的主机/端口/用户名/类型可先改再获取;密码留空时沿用已保存的密码。
            var probe = IntegrationRequestValidator.ValidateCatalog(request, config.Password);
            return Results.Ok(await catalog.ListAsync(probe, cancellationToken));
        });

        return endpoints;
    }

    private static string Project(HttpContext context) => ProjectStore.NormalizeCode(context.Request.Query["project"]);
}
