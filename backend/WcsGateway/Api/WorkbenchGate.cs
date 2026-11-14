using WcsGateway.Data;

namespace WcsGateway.Api;

/// <summary>
/// Workbench 模式门禁:仅开发本机(Platform:Mode=Workbench)放行,
/// 生产(Runtime)一律 404,不暴露调试端点的存在性。
/// </summary>
public static class WorkbenchGate
{
    public static RouteGroupBuilder RequireWorkbench(this RouteGroupBuilder group)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            var platform = context.HttpContext.RequestServices.GetRequiredService<PlatformOptions>();
            if (!platform.IsWorkbench)
                return Results.NotFound(new { detail = "当前为运行模式,调试能力未启用。" });
            return await next(context);
        });
        return group;
    }
}
