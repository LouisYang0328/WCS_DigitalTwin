using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record AiAskResult(string Answer, string Source, string Model, JsonObject Context);

/// <summary>
/// 项目问答：先把场景文档/绑定/版本/照片压成结构化统计上下文，
/// 在线交给模型（只依据上下文作答），离线用确定性统计回答常见数量问题。
/// 不发送整份场景文档、不发送密钥，系统提示明确禁止模型编造设备数量。
/// </summary>
public sealed class AiAskService(
    ProjectStore projects, SceneVersionStore scenes, BindingStore bindings,
    ModelAssetStore assets, PhotoCalibrationStore calibrations, TemplateStore templates,
    AiProviderFactory factory, AiAskLogStore logStore)
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt = """
        你是 WCS 数字孪生项目的只读问答助手。用户会给你一个问题，以及一份 JSON 格式的项目统计上下文。
        规则：
        * 只能依据上下文里的字段回答，用简体中文，简洁准确；
        * 涉及数量时必须给出上下文中的确切数字，并说明它来自哪个字段（如 objects.byKind.crane）；
        * 上下文没有的数据，明确回答「当前项目数据中没有该信息」，不得推测、不得编造设备数量或现场情况；
        * 不要输出 JSON，不要复述整份上下文，不要讨论与项目无关的话题。
        """;

    /// <summary>
    /// 回答一个问题，并把这次对话（成功或失败）追加到项目的 txt 对话日志。
    /// 日志写入失败只记告警，绝不影响问答结果本身。
    /// </summary>
    public async Task<AiAskResult> AskAsync(string project, string sceneId, string question,
        string actor = "", CancellationToken cancellationToken = default)
    {
        question = (question ?? "").Trim();
        if (string.IsNullOrWhiteSpace(question)) throw new ArgumentException("请输入要询问的问题。");
        if (question.Length > 500) throw new ArgumentException("问题不能超过 500 个字符。");

        var stopwatch = Stopwatch.StartNew();
        AiAskResult? result = null;
        string failure = "";
        try
        {
            return result = await AskCoreAsync(project, sceneId, question, cancellationToken);
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException
            or OperationCanceledException or TaskCanceledException)
        {
            failure = error switch
            {
                OperationCanceledException => "模型响应超时或请求被取消，请稍后重试或调大超时设置。",
                HttpRequestException => $"无法连接模型服务：{error.Message}",
                _ => error.Message
            };
            throw;
        }
        finally
        {
            stopwatch.Stop();
            var source = result?.Source ?? "error";
            var model = result?.Model ?? "";
            var context = result?.Context;
            // 记日志是旁路：这里任何异常都不能盖掉问答本身的结果或原始错误。
            try
            {
                await logStore.AppendAsync(project, await logStore.ResolveDirectoryAsync(project), new AiAskLogEntry(
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    sceneId, source, model, question,
                    result?.Answer ?? failure, stopwatch.ElapsedMilliseconds, actor,
                    context is null ? "" : Summarize(context)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // AppendAsync 内部已回退默认目录并记告警，这里只兜底吞掉，避免影响响应。
            }
        }
    }

    private async Task<AiAskResult> AskCoreAsync(string project, string sceneId, string question,
        CancellationToken cancellationToken)
    {
        var context = await BuildContextAsync(project, sceneId, cancellationToken);
        AiRuntime runtime;
        try { runtime = await factory.ResolveAsync(project, cancellationToken); }
        catch (ArgumentException exception) { throw new ArgumentException($"AI 配置无效：{exception.Message}"); }

        if (!runtime.Options.IsLive || runtime.Chat is null)
            return new AiAskResult(OfflineAnswer(question, context), "offline", "rules-v1", context);

        var messages = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
            new JsonObject { ["role"] = "user", ["content"] = JsonSerializer.Serialize(new { question, context }, WebOptions) });
        var answer = await runtime.Chat.CompleteAsync(runtime.Options.Model, messages,
            cancellationToken, jsonMode: false);
        return new AiAskResult(answer.Trim(), "model", runtime.Options.Model, context);
    }

    /// <summary>对话日志里的"依据"摘要：对象总数、分类计数与场景版本，与页面展示保持一致。</summary>
    public static string Summarize(JsonObject context)
    {
        var objects = context["objects"] as JsonObject ?? new JsonObject();
        var byKind = objects["byKind"] as JsonObject ?? new JsonObject();
        var breakdown = string.Join(" / ", byKind.Select(item => $"{item.Key} {item.Value?.GetValue<int>() ?? 0}"));
        var version = context["scene"]?["version"]?.GetValue<string>() ?? "";
        return $"对象 {objects["total"]?.GetValue<int>() ?? 0} 个 · {(breakdown.Length > 0 ? breakdown : "无对象统计")} · 版本 {(version.Length > 0 ? version : "无")}";
    }

    public async Task<JsonObject> BuildContextAsync(string project, string sceneId,
        CancellationToken cancellationToken = default)
    {
        var record = await projects.GetAsync(project, cancellationToken);
        var model = await projects.GetModelAsync(project, cancellationToken);
        var modelNode = JsonSerializer.SerializeToNode(model, WebOptions) as JsonObject ?? new JsonObject();
        var versions = await scenes.ListAsync(project, sceneId, cancellationToken);
        var chosen = versions.FirstOrDefault(item => item.Status == "published") ?? versions.FirstOrDefault();
        var docJson = chosen is null
            ? null
            : (await scenes.GetAsync(project, sceneId, chosen.Version, cancellationToken))?.DocJson;

        var sceneSource = chosen is not null ? "version" : "none";
        var sceneVersion = chosen?.Version ?? "";
        var sceneStatus = chosen?.Status ?? "";
        if (chosen is null &&
            (string.Equals(sceneId, "default", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(sceneId, templates.Get(record?.Template)?.Code, StringComparison.OrdinalIgnoreCase)))
        {
            var fallback = TemplateSceneLoader.TryLoad(templates, project, record?.Template, sceneId);
            if (fallback is not null)
            {
                docJson = fallback.Document.ToJsonString();
                sceneSource = $"template:{fallback.TemplateCode}";
                sceneVersion = $"模板基线 {fallback.TemplateCode}@{fallback.Version}";
                sceneStatus = "template";
            }
        }
        var document = string.IsNullOrWhiteSpace(docJson)
            ? new JsonObject()
            : JsonNode.Parse(docJson) as JsonObject ?? new JsonObject();
        var objects = document["objects"]?.AsArray() ?? [];

        var byKind = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byFloor = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var crossFloor = 0;
        var assumed = 0;
        foreach (var node in objects)
        {
            if (node is not JsonObject item) continue;
            var kind = item["kind"]?.GetValue<string>() ?? "unknown";
            var floor = item["floor"]?.GetValue<string>() ?? "unknown";
            byKind[kind] = byKind.GetValueOrDefault(kind) + 1;
            byFloor[floor] = byFloor.GetValueOrDefault(floor) + 1;
            if (floor == "*") crossFloor++;
            if (item["assumed"] is JsonObject assumptions && assumptions.Count > 0) assumed++;
            else if (item["assumed"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on) assumed++;
        }

        var bound = (await bindings.ListAsync(project, sceneId, cancellationToken)).Count;
        var photoCount = (await assets.ListAsync(project, cancellationToken)).Count(item => item.Kind == "photo");
        var calibrationCount = (await calibrations.ListAsync(project, sceneId, cancellationToken)).Count;

        return new JsonObject
        {
            ["projectCode"] = project,
            ["projectName"] = record?.Name ?? "",
            ["customer"] = record?.Customer ?? "",
            ["template"] = record?.Template ?? "",
            ["sceneId"] = sceneId,
            ["model"] = modelNode,
            ["scene"] = new JsonObject
            {
                ["hasDocument"] = !string.IsNullOrWhiteSpace(docJson),
                ["source"] = sceneSource,
                ["version"] = sceneVersion,
                ["status"] = sceneStatus,
                ["versionCount"] = versions.Count,
                ["latestVersion"] = versions.FirstOrDefault()?.Version ?? "",
                ["publishedVersion"] = versions.FirstOrDefault(item => item.Status == "published")?.Version ?? ""
            },
            ["objects"] = new JsonObject
            {
                ["total"] = objects.Count,
                ["byKind"] = ToCounts(byKind),
                ["byFloor"] = ToCounts(byFloor),
                ["crossFloor"] = crossFloor,
                ["assumed"] = assumed,
                ["bound"] = bound
            },
            ["photos"] = new JsonObject
            {
                ["assets"] = photoCount,
                ["calibrations"] = calibrationCount
            }
        };
    }

    private static JsonObject ToCounts(IReadOnlyDictionary<string, int> counts)
    {
        var result = new JsonObject();
        foreach (var (key, value) in counts.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            result[key] = value;
        return result;
    }

    /// <summary>离线只回答能由统计字段直接确定的问题，其余明确说明能力边界。public 供回归直接断言。</summary>
    public static string OfflineAnswer(string question, JsonObject context)
    {
        var objects = context["objects"] as JsonObject ?? new JsonObject();
        var byKind = objects["byKind"] as JsonObject ?? new JsonObject();
        var byFloor = objects["byFloor"] as JsonObject ?? new JsonObject();
        var scene = context["scene"] as JsonObject ?? new JsonObject();
        var photos = context["photos"] as JsonObject ?? new JsonObject();
        var total = objects["total"]?.GetValue<int>() ?? 0;
        var crossFloor = objects["crossFloor"]?.GetValue<int>() ?? 0;
        var bound = objects["bound"]?.GetValue<int>() ?? 0;
        var version = scene["version"]?.GetValue<string>() ?? "";
        var label = string.IsNullOrEmpty(version) ? "当前还没有场景版本。" : $"统计基于场景版本 {version}。";
        int Kind(string key) => byKind[key]?.GetValue<int>() ?? 0;

        if (Has(question, "堆垛", "crane", "stacker", "行车", "tc0"))
            return $"{label}本项目共有 **{Kind("crane")} 台堆垛机**（kind=crane），其中跨层运行实例 {crossFloor} 台。依据：objects.byKind.crane。";
        if (Has(question, "输送", "conveyor", "cv0"))
            return $"{label}本项目共有 **{Kind("conveyor")} 段输送设备**（kind=conveyor）。依据：objects.byKind.conveyor。";
        if (Has(question, "货架", "立体库", "rack"))
            return $"{label}本项目共有 **{Kind("rack")} 组货架**（kind=rack）。依据：objects.byKind.rack。";
        if (Has(question, "多少台设备", "设备总数", "对象总数", "一共多少", "总共多少", "总数量",
                "所有设备", "多少对象", "多少个对象", "多少个设备", "多少设备", "总共有多少",
                "全部对象", "所有对象"))
        {
            var breakdown = string.Join("、", byKind.Select(item => $"{item.Key} {item.Value?.GetValue<int>() ?? 0}"));
            return $"{label}场景对象共 **{total} 个**（{breakdown}）。依据：objects.total / objects.byKind。";
        }
        if (Has(question, "楼层", "几层", "层", "floor"))
        {
            var floors = string.Join("；", byFloor.Select(item => $"{item.Key}：{item.Value?.GetValue<int>() ?? 0} 个对象"));
            return $"{label}场景中出现 {byFloor.Count} 个楼层标识：{floors}。依据：objects.byFloor（建模结构见 model.floors）。";
        }
        if (Has(question, "库区", "区域", "zone"))
        {
            var zones = context["model"]?["zones"] as JsonArray;
            return zones is { Count: > 0 }
                ? $"本项目建模结构定义了 **{zones.Count} 个库区**。依据：model.zones。"
                : "当前项目建模结构中没有库区信息。依据：model.zones 为空。";
        }
        if (Has(question, "版本", "version", "发布"))
            return $"本项目场景共有 {scene["versionCount"]?.GetValue<int>() ?? 0} 个版本，最新 {scene["latestVersion"]?.GetValue<string>() ?? "-"}，"
                 + $"已发布 {scene["publishedVersion"]?.GetValue<string>() ?? "无"}。依据：scene。";
        if (Has(question, "绑定", "binding"))
            return $"{label}当前场景已建立 **{bound} 条对象绑定**（共 {total} 个对象）。依据：objects.bound。";
        if (Has(question, "照片", "标定", "photo"))
            return $"本项目共有 {photos["assets"]?.GetValue<int>() ?? 0} 张照片资产、"
                 + $"{photos["calibrations"]?.GetValue<int>() ?? 0} 条标定记录。依据：photos。";

        return "当前是离线启发式（尚未配置模型服务），只能回答基于项目统计的数量类问题。"
             + $"可试试：多少台堆垛机、多少段输送、几组货架、有多少对象、楼层分布、绑定情况、有多少照片资产。{label}"
             + "在「AI 服务配置」里填入服务商网址、模型与 Key 后即可自由提问。";
    }

    private static bool Has(string text, params string[] keywords) =>
        keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
}
