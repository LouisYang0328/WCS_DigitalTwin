using WcsGateway.Data;
using WcsGateway.S7;
using WcsGateway.S7.Profiles;
using WcsGateway.S7.Protocols;

namespace WcsGateway.Api;

public static class S7Endpoints
{
    public static IEndpointRouteBuilder MapS7Endpoints(this IEndpointRouteBuilder endpoints)
    {
        // 只读诊断:协议目录、点位模板、连接状态与点位值。运维和生产排障可用。
        var diagnostics = endpoints.MapGroup("/api/s7").RequireAuthorization(PlatformPolicies.Diagnostics);
        diagnostics.MapGet("/protocols", () => Results.Ok(DeviceProtocols.All));
        diagnostics.MapGet("/profiles", (S7ProfileRegistry profiles) => Results.Ok(profiles.List()));
        diagnostics.MapGet("/profiles/{id}", (string id, S7ProfileRegistry profiles) =>
            profiles.Get(id) is { } profile ? Results.Ok(profile) : Missing("点位模板不存在。"));

        diagnostics.MapGet("/devices", (HttpContext context, S7ConnectionManager manager, PlatformOptions platform) =>
        {
            var project = ProjectStore.NormalizeCode(context.Request.Query["project"]);
            return Results.Ok(manager.List(project).Select(device => ShapeForMode(device, platform)));
        });
        diagnostics.MapGet("/devices/{id}", (string id, HttpContext context, S7ConnectionManager manager, PlatformOptions platform) =>
        {
            var project = ProjectStore.NormalizeCode(context.Request.Query["project"]);
            return manager.Get(project, id) is { } connection ? Results.Ok(ShapeForMode(connection, platform)) : Missing();
        });

        // 点位按设备 + 读取块标识定位,同名信号出现在多个块时也不会相互覆盖。
        diagnostics.MapGet("/devices/{id}/tags", (string id, HttpContext context, S7ConnectionManager manager) =>
        {
            var device = manager.Get(ProjectStore.NormalizeCode(context.Request.Query["project"]), id);
            if (device is null) return Missing();
            return Results.Ok(new
            {
                device.Id, device.Name, device.Protocol, device.State, device.IsSimulation, readOnly = true,
                blocks = device.Blocks.Select(block => new
                {
                    block.Id, block.Name, block.DbNumber, block.Area, block.StartAddress,
                    block.Quality, block.IsStale, block.LastReadAt,
                    tags = block.Tags.Select(tag => new
                    {
                        tag.Name, tag.Address, tag.ByteAddress,
                        fullAddress = device.Protocol == DeviceProtocols.S7 ? $"DB{block.DbNumber}.{tag.Address}" : tag.Address,
                        tag.DataType, tag.Value, tag.Description, tag.Length
                    })
                })
            });
        });

        // 运维操作:启停轮询。Runtime 下保留,供运维恢复/隔离单台设备。
        var ops = endpoints.MapGroup("/api/s7/devices").RequireAuthorization(PlatformPolicies.OpsConnect);
        ops.MapPost("/{id}/connect", (string id, HttpContext context, S7ConnectionManager manager) =>
            ConnectResult(manager, ProjectStore.NormalizeCode(context.Request.Query["project"]), id, connect: true));
        ops.MapPost("/{id}/disconnect", (string id, HttpContext context, S7ConnectionManager manager) =>
            ConnectResult(manager, ProjectStore.NormalizeCode(context.Request.Query["project"]), id, connect: false));

        // 配置变更:仅开发工作台(Workbench 模式 + manage:connections 权限双重门禁),
        // 生产环境整组 404,连接配置在 Runtime 下不可被接口改动。
        var manage = endpoints.MapGroup("/api/s7/devices")
            .RequireAuthorization(PlatformPolicies.ManageConnections)
            .RequireWorkbench();
        manage.MapPost("", async (ConnectionRequest request, HttpContext context, S7ConnectionManager manager) =>
        {
            var connection = await manager.CreateAsync(ProjectStore.NormalizeCode(context.Request.Query["project"]), request);
            return Results.Accepted($"/api/s7/devices/{connection.Id}", connection);
        });
        manage.MapPut("/{id}", async (string id, ConnectionRequest request, HttpContext context, S7ConnectionManager manager) =>
            await manager.UpdateAsync(ProjectStore.NormalizeCode(context.Request.Query["project"]), id, request) is { } connection
                ? Results.Ok(connection) : Missing());
        manage.MapDelete("/{id}", async (string id, HttpContext context, S7ConnectionManager manager) =>
            await manager.RemoveAsync(ProjectStore.NormalizeCode(context.Request.Query["project"]), id)
                ? Results.NoContent() : Missing());
        return endpoints;
    }

    private static async Task<IResult> ConnectResult(S7ConnectionManager manager, string project, string id, bool connect)
    {
        var connection = connect
            ? await manager.ConnectAsync(project, id)
            : await manager.DisconnectAsync(project, id);
        return connection is not null ? Results.Ok(connection) : Missing();
    }

    // 原始字节(RawBase64)是调试设施,仅 Workbench 模式下随快照返回;
    // Runtime 下剥掉,保持生产接口只暴露解码后的点位与状态。
    private static ConnectionSnapshot ShapeForMode(ConnectionSnapshot device, PlatformOptions platform) =>
        platform.IsWorkbench
            ? device
            : device with
            {
                Blocks = device.Blocks.Select(block => block with { RawBase64 = null }).ToArray()
            };

    private static IResult Missing(string detail = "设备配置不存在。") => Results.NotFound(new { detail });
}
