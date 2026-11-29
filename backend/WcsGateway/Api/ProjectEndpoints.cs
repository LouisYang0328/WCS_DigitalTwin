using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using WcsGateway.Data;
using WcsGateway.Modeling;

namespace WcsGateway.Api;

public static partial class ProjectEndpoints
{
    public static IEndpointRouteBuilder MapProjectEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // 模板目录:项目创建/维护时选择模板用,清单不含敏感信息。
        endpoints.MapGet("/api/templates", (TemplateStore templates) => Results.Ok(templates.List()))
            .RequireAuthorization(PlatformPolicies.Viewer);

        var group = endpoints.MapGroup("/api/projects").RequireAuthorization(PlatformPolicies.Viewer);

        group.MapGet("", async (ProjectStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.ListAsync(cancellationToken)));

        // 功能点注册表:管理页与交付工具按此渲染标签/默认值/锁定态,新增功能点只登记一次。
        group.MapGet("/features", () => Results.Ok(ProjectFeatures.Catalog.Select(feature => new
        {
            key = feature.Key,
            label = feature.Label,
            @default = feature.Default,
            locked = feature.Locked,
            permission = feature.Permission
        })));

        // 能力下发:页面集合 = 项目功能点 × 用户权限 × 运行模式 三方取交集;
        // 场景资源按 项目覆盖 → 模板 → 平台内置 解析,定制页面来自项目主题声明。
        group.MapGet("/{code}/capabilities", async (string code, HttpContext context,
            ProjectStore store, TemplateStore templates, PlatformOptions platform, ProjectPhotoConfigStore photoConfigs,
            AiProviderFactory aiFactory, CancellationToken cancellationToken) =>
        {
            var project = await store.GetAsync(code, cancellationToken);
            if (project is null || !project.Active) return Results.NotFound(new { detail = "项目不存在或未启用。" });
            var model = await store.GetModelAsync(code, cancellationToken);
            var photoConfig = await photoConfigs.GetAsync(project.Code, cancellationToken);
            // AI 能力按项目解析：前端保存的模型/网址/Key 立即体现在 capabilities.ai 中。
            var aiOptions = await aiFactory.ResolveOptionsAsync(project.Code, cancellationToken);
            return Results.Ok(ToCapabilities(project, context, templates, platform, model, photoConfig, aiOptions));
        });

        group.MapPost("", async (ProjectCreateRequest request, HttpContext context,
                ProjectStore store, CancellationToken cancellationToken) =>
            {
                // 校验器用 ArgumentException 表达输入错误；不转换会变成 500，前端只看到"请求失败"。
                try
                {
                    var project = await store.CreateAsync(request, Actor(context), cancellationToken);
                    return Results.Created($"/api/projects/{project.Code}", project);
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            })
            .RequireAuthorization(PlatformPolicies.ManageProjects);

        group.MapPut("/{code}", async (string code, ProjectUpdateRequest request, HttpContext context,
                ProjectStore store, CancellationToken cancellationToken) =>
            {
                try
                {
                    return await store.UpdateAsync(code, request, Actor(context), cancellationToken) is { } project
                        ? Results.Ok(project)
                        : Results.NotFound(new { detail = "项目不存在。" });
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            })
            .RequireAuthorization(PlatformPolicies.ManageProjects);

        // 项目建模结构(楼层+库区):读取面向全部登录用户(页面/看板按模型组织展示),
        // 修改属项目管理,走 manage:projects。
        group.MapGet("/{code}/model", async (string code, ProjectStore store, CancellationToken cancellationToken) =>
            await store.GetAsync(code, cancellationToken) is null
                ? Results.NotFound(new { detail = "项目不存在。" })
                : Results.Ok(await store.GetModelAsync(code, cancellationToken)));

        group.MapPut("/{code}/model", async (string code, ProjectModelRequest request, HttpContext context,
                ProjectStore store, CancellationToken cancellationToken) =>
            {
                if (await store.GetAsync(code, cancellationToken) is null)
                    return Results.NotFound(new { detail = "项目不存在。" });
                try
                {
                    var model = ProjectModelValidator.Validate(request);
                    return Results.Ok(await store.SaveModelAsync(code, model, Actor(context), cancellationToken));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            })
            .RequireAuthorization(PlatformPolicies.ManageProjects);

        return endpoints;
    }

    private static object ToCapabilities(ProjectRecord project, HttpContext context,
        TemplateStore templates, PlatformOptions platform, ProjectModelConfig model,
        ProjectPhotoConfig photoConfig, AiOptions aiOptions)
    {
        var features = new Dictionary<string, bool>(project.Features);
        // 模拟器是 Workbench 专属设施,Runtime 下无论功能点如何都不出现在页面集合里。
        if (!platform.IsWorkbench) features[ProjectFeatures.Simulator] = false;

        var pages = new List<ProjectPage>();
        if (features[ProjectFeatures.Twin])
            pages.Add(new ProjectPage(ProjectFeatures.Twin, "三维现场", $"/p/{project.Code}"));
        if (features[ProjectFeatures.Devices] && HasPermission(context, PlatformPermissions.ManageConnections))
            pages.Add(new ProjectPage(ProjectFeatures.Devices, "设备连接", $"/p/{project.Code}/devices"));
        if (features[ProjectFeatures.Simulator] && HasPermission(context, PlatformPermissions.DevSimulator))
            pages.Add(new ProjectPage(ProjectFeatures.Simulator, "模拟 PLC", $"/p/{project.Code}/simulator"));
        // 集成互联是平台级设施(数据库/缓存连接目标),不按项目功能点开关,仅按权限放行。
        if (HasPermission(context, PlatformPermissions.ManageIntegrations))
            pages.Add(new ProjectPage("integrations", "集成互联", $"/p/{project.Code}/integrations"));
        // 项目管理(新建项目/建模/CAD 图纸)同样只按权限放行。
        if (HasPermission(context, PlatformPermissions.ManageProjects))
            pages.Add(new ProjectPage("admin", "项目管理", $"/p/{project.Code}/admin"));
        // CAD 建模工作台:项目功能点 + model:import 权限共同决定;Runtime 下不变(建模写入本身被 Workbench 拦住)。
        if (features.TryGetValue(ProjectFeatures.Modeling, out var modeling) && modeling &&
            HasPermission(context, PlatformPermissions.ModelImport))
            pages.Add(new ProjectPage("modeling", "CAD 建模", $"/p/{project.Code}/modeling"));
        pages.AddRange(CustomPages(project, context));

        var layoutUrl = templates.ResolveSceneAsset(project.Code, project.Template, "layout.js", "/assets/conveyor-layout.js");
        var mappingUrl = templates.ResolveSceneAsset(project.Code, project.Template, "mapping.js", "/assets/conveyor-s7-mapping.js");

        return new
        {
            project.Code,
            project.Name,
            project.Customer,
            project.Template,
            mode = platform.IsWorkbench ? PlatformModes.Workbench : PlatformModes.Runtime,
            features,
            theme = project.Theme,
            scene = new
            {
                layoutUrl,
                mappingUrl,
                key = $"{layoutUrl}|{mappingUrl}",
                hasTemplateScene = TemplateSceneLoader.CanResolve(templates, project.Code, project.Template)
            },
            model,
            photoConfig,
            // AI 能力只下发状态与模型名，绝不回显密钥；与 /ai/config 共用唯一生成处。
            ai = AiProjectConfigStore.Capabilities(aiOptions),
            pages,
            // 顶栏导航:由页面集合 + 导航注册表装配,前端只遍历不判断。
            nav = ProjectNavigation.Build(pages)
        };
    }

    // 定制页面经项目主题 theme.customPages 声明:[{ "key": "Overview", "label": "项目概览", "permission": "view:twin" }]
    // key 对应前端 web/src/projects/{code}/pages/{key}.vue;permission 缺省为登录即可见。
    private static IEnumerable<ProjectPage> CustomPages(ProjectRecord project, HttpContext context)
    {
        if (project.Theme?["customPages"] is not JsonArray declared) yield break;
        foreach (var node in declared)
        {
            if (node is not JsonObject entry) continue;
            var key = entry["key"]?.GetValue<string>() ?? "";
            var label = entry["label"]?.GetValue<string>() ?? "";
            var permission = entry["permission"]?.GetValue<string>();
            if (!CustomPageKey().IsMatch(key) || label.Length is < 1 or > 40) continue;
            if (!string.IsNullOrWhiteSpace(permission) && !HasPermission(context, permission)) continue;
            yield return new ProjectPage($"x:{key}", label, $"/p/{project.Code}/x/{key}", Custom: true);
        }
    }

    private static bool HasPermission(HttpContext context, string permission) =>
        context.User.FindAll("perm").Any(claim => claim.Value == permission);

    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? "system";

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$")]
    private static partial Regex CustomPageKey();
}
