using Microsoft.Extensions.FileProviders;
using WcsGateway.Api;
using WcsGateway.Configuration;
using WcsGateway.Data;
using WcsGateway.S7;
using WcsGateway.S7.Protocols;
using WcsGateway.S7.Simulation;

var builder = WebApplication.CreateBuilder(args);
var webRoot = GatewayServices.FindWebRoot();
// 本机专用配置不入库：服务器环境优先使用 MySql__* / Security__* / Platform__* 环境变量覆盖。
// Local 文件在默认源(含环境变量)之后追加,因此最后必须再压一层环境变量,
// 保证服务器上的环境变量始终优先于任何意外带出的本机配置。
builder.Configuration.AddJsonFile(Path.Combine(webRoot, "backend", "WcsGateway", "appsettings.Local.json"), optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();
builder.WebHost.UseUrls(builder.Configuration["Gateway:ListenUrl"] ?? "http://127.0.0.1:5080");
builder.Services.AddPlatform(builder.Configuration);
builder.Services.AddS7Gateway(builder.Configuration, webRoot);
builder.Services.AddModeling(builder.Configuration, webRoot);
// 模拟器是开发工作台设施,仅 Workbench 模式注册并启动;Runtime 下进程内根本不存在。
var isWorkbench = string.Equals(builder.Configuration["Platform:Mode"], PlatformModes.Workbench,
    StringComparison.OrdinalIgnoreCase);
if (isWorkbench)
{
    builder.Services.AddSingleton<S7SimulatorFleet>();
    builder.Services.AddHostedService(provider => provider.GetRequiredService<S7SimulatorFleet>());
}

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.StatusCode;
        var detail = ex.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? "请求体超过允许大小。"
            : "请求格式无效。";
        await context.Response.WriteAsJsonAsync(new { detail });
    }
    catch (ArgumentException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { detail = ex.Message });
    }
    catch (S7GatewayStoppingException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { detail = ex.Message });
    }
    catch (IOException ex) when (!context.Response.HasStarted)
    {
        app.Logger.LogError(ex, "Gateway storage failure");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { detail = "配置存储失败，请检查磁盘和文件权限。运行配置未变更。" });
    }
    catch (UnauthorizedAccessException ex) when (!context.Response.HasStarted)
    {
        app.Logger.LogError(ex, "Gateway storage access denied");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { detail = "配置存储无访问权限。运行配置未变更。" });
    }
});
app.UseAuthentication();
app.UseAuthorization();

// 仅公开页面与静态资源，不把源码、运行配置和测试文件作为网站文件提供。
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(Path.Combine(webRoot, "assets")), RequestPath = "/assets"
});

// 模板包目录:场景布局/映射等模板资源经 /templates 暴露,由 capabilities 按项目解析引用。
var templatesRoot = Path.Combine(webRoot, "templates");
if (Directory.Exists(templatesRoot))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(templatesRoot), RequestPath = "/templates"
    });
}

// web/ 下的 Vue 工程构建到 app/：落地在站点根，bundle 走 /bundle，页面内的相对链接
// （devices.html、simulator.html）与旧版保持一致。未构建时回退到根目录的旧版单页。
var appRoot = Path.Combine(webRoot, "app");
if (Directory.Exists(appRoot))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(appRoot)
    });
}
var indexPage = File.Exists(Path.Combine(appRoot, "index.html"))
    ? Path.Combine(appRoot, "index.html")
    : Path.Combine(webRoot, "index.html");
app.MapGet("/", () => Results.File(indexPage, "text/html; charset=utf-8"));
app.MapGet("/index.html", () => Results.File(indexPage, "text/html; charset=utf-8"));
app.MapGet("/legacy.html", (HttpContext context) =>
    RequirePageRole(context, Path.Combine(webRoot, "index.html"), PlatformRoles.Viewer));
// SPA 收编后：工程页是前端路由，页面级角色守卫保持不变；旧的 .html 地址 301 到新路径。
app.MapGet("/devices", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Engineer));
// 模拟器页面只在 Workbench 模式暴露,Runtime 直接 404。
if (isWorkbench)
{
    app.MapGet("/simulator", (HttpContext context) =>
        RequirePageRole(context, indexPage, PlatformRoles.Engineer));
    app.MapGet("/simulator.html", (HttpContext context) =>
        Results.Redirect("/simulator" + context.Request.QueryString.Value, permanent: true));
}
app.MapGet("/devices.html", (HttpContext context) =>
    Results.Redirect("/devices" + context.Request.QueryString.Value, permanent: true));
// 项目路由:/p/{code} 是项目三维落地页,工程子页沿用角色守卫;项目是否存在由前端
// capabilities 接口判定(不存在则回落默认项目)。模拟器项目页同样只在 Workbench 暴露。
app.MapGet("/p/{code}", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Viewer));
app.MapGet("/p/{code}/devices", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Engineer));
app.MapGet("/p/{code}/integrations", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Engineer));
app.MapGet("/p/{code}/admin", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Engineer));
// 建模工作台:页面只是壳,真正的写入门禁在接口(Workbench + model:*)。
app.MapGet("/p/{code}/modeling", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Engineer));
// 定制页面由前端按 capabilities 动态解析组件,服务端只做登录守卫。
app.MapGet("/p/{code}/x/{pageKey}", (HttpContext context) =>
    RequirePageRole(context, indexPage, PlatformRoles.Viewer));
if (isWorkbench)
{
    app.MapGet("/p/{code}/simulator", (HttpContext context) =>
        RequirePageRole(context, indexPage, PlatformRoles.Engineer));
}
app.MapGet("/api/health", async (PlatformDatabase database, CancellationToken cancellationToken) =>
{
    string databaseState;
    try { databaseState = await database.CheckAsync(cancellationToken); }
    catch (Exception) when (!cancellationToken.IsCancellationRequested) { databaseState = "unavailable"; }
    return Results.Ok(new
    {
        status = "ok",
        database = databaseState,
        protocols = DeviceProtocols.All.Select(item => item.Id),
        readOnly = true,
        time = DateTimeOffset.UtcNow
    });
});
app.MapPlatformEndpoints();
app.MapProjectEndpoints();
app.MapS7Endpoints();
app.MapIntegrationEndpoints();
app.MapCadEndpoints();
app.MapModelingEndpoints();
app.MapAiConfigEndpoints();
// 模拟器端点整组仅 Workbench 模式挂载,Runtime 返回 404。
if (isWorkbench)
{
    app.MapS7SimulatorEndpoints();
}
app.Run();

static IResult RequirePageRole(HttpContext context, string file, string minimumRole)
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        // 保留 query（如 ?deviceId=3），登录后按原样回跳；hash 只在浏览器侧，由前端 SPA 自行保留。
        var returnUrl = (context.Request.Path.Value ?? "/") + context.Request.QueryString.Value;
        return Results.Redirect($"/?next={Uri.EscapeDataString(returnUrl)}");
    }
    var allowed = minimumRole switch
    {
        PlatformRoles.Viewer => context.User.IsInRole(PlatformRoles.Viewer) ||
            context.User.IsInRole(PlatformRoles.Engineer) || context.User.IsInRole(PlatformRoles.SuperAdmin),
        _ => context.User.IsInRole(PlatformRoles.Engineer) || context.User.IsInRole(PlatformRoles.SuperAdmin)
    };
    if (!allowed)
    {
        return Results.Content("""
            <!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8"><title>没有访问权限</title>
            <style>body{margin:0;display:grid;place-items:center;min-height:100vh;background:#f3f6f8;color:#29414d;font-family:system-ui,'Microsoft YaHei',sans-serif}main{max-width:420px;padding:36px;border:1px solid #d8e1e5;border-radius:10px;background:white}a{color:#247d91}</style>
            </head><body><main><h1>没有访问权限</h1><p>当前账号只能查看整体视图和数据看板，协议、设备连接与模拟器由运维工程师维护。</p><a href="/">返回整体视图</a></main></body></html>
            """, "text/html; charset=utf-8", statusCode: StatusCodes.Status403Forbidden);
    }
    return Results.File(file, "text/html; charset=utf-8");
}
