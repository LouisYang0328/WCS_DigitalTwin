using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using WcsGateway.Configuration;
using WcsGateway.Data;

namespace WcsGateway.Api;

/// <summary>
/// 项目 CAD 图纸:上传/列表/删除属项目管理(manage:projects),
/// 列表与内容读取面向全部登录用户(客户可查看图纸)。文件存服务端数据目录,
/// 内容经本接口鉴权下发,不走静态文件路径。
/// </summary>
public static class CadEndpoints
{
    public static IEndpointRouteBuilder MapCadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/projects/{code}/cad").RequireAuthorization(PlatformPolicies.Viewer);

        group.MapGet("", (string code, CadFileStore store) =>
            Results.Ok(store.List(ProjectStore.NormalizeCode(code)).Select(ToResponse)));

        group.MapGet("/{file}/content", (string code, string file, CadFileStore store, HttpContext context) =>
        {
            var path = store.ResolvePath(ProjectStore.NormalizeCode(code), file);
            if (path is null) return Results.NotFound(new { detail = "图纸不存在。" });
            var contentType = ContentTypeOf(path);
            // PDF/图片内联预览,二进制图纸(dwg/dxf)一律作为附件下载。
            var inline = contentType is "application/pdf" or "image/png" or "image/jpeg";
            var entry = store.List(ProjectStore.NormalizeCode(code))
                .FirstOrDefault(item => string.Equals(item.File, file, StringComparison.OrdinalIgnoreCase));
            // 物理文件残留但元数据缺失时按 404 处理，避免 First() 抛成 500。
            if (entry is null) return Results.NotFound(new { detail = "图纸元数据不存在。" });
            context.Response.Headers.ContentDisposition =
                $"{(inline ? "inline" : "attachment")}; filename*=UTF-8''{Uri.EscapeDataString(entry.DisplayName)}";
            return Results.File(path, contentType);
        });

        var manage = endpoints.MapGroup("/api/projects/{code}/cad")
            .RequireAuthorization(PlatformPolicies.ManageProjects);

        manage.MapPost("", async (string code, HttpContext context, CadFileStore store,
                ProjectStore projects, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                if (await projects.GetAsync(project, cancellationToken) is null)
                    return Results.NotFound(new { detail = "项目不存在。" });
                var form = await context.Request.ReadFormAsync(cancellationToken);
                var upload = form.Files.GetFile("file");
                if (upload is null || upload.Length == 0)
                    return Results.BadRequest(new { detail = "请选择要上传的图纸文件。" });
                if (upload.Length > CadFileStore.MaxFileBytes)
                    return Results.BadRequest(new { detail = $"图纸超过大小上限({CadFileStore.MaxFileBytes / 1024 / 1024} MB)。" });
                await using var content = upload.OpenReadStream();
                try
                {
                    // CadFileStore 用 ArgumentException 表达格式/空文件等输入错误，转成 400 让前端能提示具体原因。
                    var entry = await store.AddAsync(project, upload.FileName, content,
                        Actor(context), cancellationToken);
                    return Results.Created($"/api/projects/{project}/cad/{entry.File}", ToResponse(entry));
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            })
            // 上传体上限 56MB(50MB 文件 + 表单开销);不挂防伪中间件,沿用会话 Cookie 鉴权。
            .WithMetadata(new RequestSizeLimitAttribute(56L * 1024 * 1024))
            .DisableAntiforgery();

        manage.MapDelete("/{file}", (string code, string file, CadFileStore store) =>
            store.Remove(ProjectStore.NormalizeCode(code), file)
                ? Results.NoContent()
                : Results.NotFound(new { detail = "图纸不存在。" }));

        return endpoints;
    }

    private static object ToResponse(CadFileEntry entry) => new
    {
        entry.File,
        entry.DisplayName,
        entry.Size,
        entry.UploadedBy,
        entry.UploadedAt,
        previewable = ContentTypeOf(entry.File) is "application/pdf" or "image/png" or "image/jpeg"
    };

    private static string ContentTypeOf(string file) =>
        Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".dxf" => "application/dxf",
            _ => "application/octet-stream"
        };

    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? "system";
}
