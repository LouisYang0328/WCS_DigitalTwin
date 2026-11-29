using System.Diagnostics;
using System.Text.Json.Nodes;
using WcsGateway.Data;
using WcsGateway.Modeling;

namespace WcsGateway.Api;

/// <summary>
/// 项目级 AI 服务配置与问答。
///   * GET  /api/projects/{code}/ai/config      —— 读取生效配置（Key 只回 sk-****尾号）
///   * PUT  /api/projects/{code}/ai/config      —— 保存（manage:projects + Workbench）
///   * POST /api/projects/{code}/ai/config/test —— 连通性测试（不回显 Key）
///   * POST /api/projects/{code}/ai/ask         —— 项目问答（登录即可问；对话写入 txt 日志）
///   * GET  /api/projects/{code}/ai/log/latest  —— 对话日志最新一条（只读今天的日志文件尾部）
///   * GET  /api/projects/{code}/ai/config/log/dirs   —— 文件夹选择弹层的目录清单（只列文件夹名）
///   * POST /api/projects/{code}/ai/config/log/probe  —— 对话日志目录可写性检查（不落盘）
/// 配置变更只在 Workbench 开放，与连接/集成配置同一约束；Runtime 下写入整组 404。
/// </summary>
public static class AiConfigEndpoints
{
    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? "system";
    public static IEndpointRouteBuilder MapAiConfigEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // 国内主流 OpenAI 兼容服务商目录：只提供表单默认值与提示，不含任何密钥。
        endpoints.MapGet("/api/ai/vendors", () => Results.Ok(AiVendors.All.Select(vendor => new
            {
                id = vendor.Id,
                label = vendor.Label,
                endpoint = vendor.Endpoint,
                model = vendor.Model,
                visionModel = vendor.VisionModel,
                supportsVision = vendor.SupportsVision,
                supportsJsonMode = vendor.SupportsJsonMode,
                models = vendor.Models,
                visionModels = vendor.VisionModels,
                note = vendor.Note
            })))
            .RequireAuthorization(PlatformPolicies.Viewer);

        var read = endpoints.MapGroup("/api/projects/{code}/ai")
            .RequireAuthorization(PlatformPolicies.Viewer);

        read.MapGet("/config", async (string code, AiProjectConfigStore store, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            return Results.Ok(store.ToResponse(project, await store.GetAsync(project, token)));
        });

        read.MapPost("/ask", async (string code, AiAskRequest request, AiAskService ask,
            HttpContext http, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var sceneId = string.IsNullOrWhiteSpace(request.SceneId) ? "default" : request.SceneId.Trim();
            try
            {
                var result = await ask.AskAsync(project, sceneId, request.Question ?? "", Actor(http), token);
                return Results.Ok(new
                {
                    answer = result.Answer,
                    source = result.Source,
                    model = result.Model,
                    context = result.Context,
                    loggedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
                });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { detail = exception.Message });
            }
            catch (OperationCanceledException)
            {
                // 超时与取消同样已写入对话日志，这里给出可读原因而不是 500。
                return Results.BadRequest(new { detail = "模型响应超时，请稍后重试或调大「超时（秒）」。" });
            }
            catch (HttpRequestException exception)
            {
                return Results.BadRequest(new { detail = $"无法连接模型服务：{exception.Message}" });
            }
        });

        // 对话日志：页面只展示最新一条。读取的是今天的 txt 日志文件尾部。
        read.MapGet("/log/latest", async (string code, AiAskLogStore logStore, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var snapshot = await logStore.ReadLatestAsync(project, null, token);
            return Results.Ok(new
            {
                directory = snapshot.Directory,
                file = snapshot.File,
                entry = snapshot.Entry
            });
        });

        var write = endpoints.MapGroup("/api/projects/{code}/ai/config")
            .RequireAuthorization(PlatformPolicies.ManageProjects).RequireWorkbench();

        write.MapPut("", async (string code, AiProjectConfigRequest request, ProjectStore projects,
            AiProjectConfigStore store, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            if (await projects.GetAsync(project, token) is null)
                return Results.NotFound(new { detail = "项目不存在。" });
            try
            {
                // 改了对话日志目录：保存前先探针确认可写，避免保存后日志悄悄写不进去。
                if (!string.IsNullOrWhiteSpace(request.LogDirectory))
                    AiAskLogStore.EnsureWritable(AiProjectConfigStore.NormalizeLogDirectory(request.LogDirectory));
                var record = await store.SaveAsync(project, request, token);
                return Results.Ok(store.ToResponse(project, record));
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { detail = exception.Message });
            }
        });

        // 文件夹选择弹层：只列出子文件夹名（不返回文件），目标路径不存在时上溯到最近存在的上级。
        write.MapGet("/log/dirs", (string code, string? path) =>
            Results.Ok(AiAskLogStore.ListDirectories(path)));

        // 手动输入目录后的可写性检查，不落盘。
        write.MapPost("/log/probe", (string code, AiLogProbeRequest request) =>
        {
            try
            {
                var directory = AiProjectConfigStore.NormalizeLogDirectory(request.Path);
                if (directory.Length == 0)
                    return Results.Ok(new { ok = false, detail = "请输入文件夹路径，或留空使用默认目录。" });
                AiAskLogStore.EnsureWritable(directory);
                return Results.Ok(new { ok = true, path = directory, detail = "目录可写，保存配置后对话日志将写入这里。" });
            }
            catch (ArgumentException exception)
            {
                return Results.Ok(new { ok = false, detail = exception.Message });
            }
        });

        // 试连：请求体为当前表单草稿（可含尚未保存的 Key），只叠加到已保存配置上做一次真实调用，不落盘。
        write.MapPost("/test", async (string code, AiProjectConfigRequest? draft, AiProviderFactory factory,
            CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            AiRuntime runtime;
            try
            {
                runtime = AiProjectConfigStore.HasOverrides(draft)
                    ? await factory.ResolveDraftAsync(project, draft!, token)
                    : await factory.ResolveAsync(project, token);
            }
            catch (ArgumentException exception)
            {
                return Results.Ok(new { ok = false, detail = $"AI 配置无效：{exception.Message}" });
            }
            if (!runtime.Options.HasKey)
                return Results.Ok(new
                {
                    ok = false,
                    detail = "尚未填写 API Key；填写后可直接测试，无需先保存。"
                });
            if (string.IsNullOrWhiteSpace(runtime.Options.Endpoint))
                return Results.Ok(new
                {
                    ok = false,
                    detail = "请填写服务商网址（Chat Completions）。"
                });

            var chat = runtime.Chat ?? factory.CreateChatClient(runtime.Options);
            var messages = new JsonArray(
                new JsonObject { ["role"] = "user", ["content"] = "请只回复两个字：可用" });
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var reply = await chat.CompleteAsync(runtime.Options.Model, messages, token, jsonMode: false);
                stopwatch.Stop();
                return Results.Ok(new
                {
                    ok = true,
                    provider = runtime.Options.Provider,
                    model = runtime.Options.Model,
                    latencyMs = stopwatch.ElapsedMilliseconds,
                    reply = reply.Trim()[..Math.Min(reply.Trim().Length, 120)]
                });
            }
            catch (ArgumentException exception)
            {
                return Results.Ok(new { ok = false, detail = exception.Message });
            }
            catch (OperationCanceledException)
            {
                return Results.Ok(new { ok = false, detail = "连接超时，请检查服务商网址与超时设置。" });
            }
            catch (HttpRequestException exception)
            {
                return Results.Ok(new { ok = false, detail = $"无法连接服务商：{exception.Message}" });
            }
        });

        return endpoints;
    }
}

public sealed record AiAskRequest(string? Question, string? SceneId);
public sealed record AiLogProbeRequest(string? Path);
