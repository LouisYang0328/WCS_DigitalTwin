using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

internal sealed record SceneImportCommand(string? JobId, JsonNode? SceneDocument, string? SceneId,
    string? Version, string? ParentVersion);

internal enum SceneImportStatus
{
    Imported,
    MissingSource,
    InvalidSceneId,
    MissingJob,
    UnfinishedJob,
    BlockingQuality,
    MissingJobDocument,
    InvalidDocument,
    MissingProject,
    MissingTemplateDocument
}

internal sealed record SceneImportOutcome(SceneImportStatus Status, string? Detail = null,
    SceneVersionInfo? Info = null, ValidationReport? Validation = null, JsonNode? Quality = null);

internal enum ScenePublishStatus
{
    Published,
    MissingVersion,
    UnexpectedVersion,
    UnreadyBindings
}

internal sealed record ScenePublishOutcome(ScenePublishStatus Status, string? Detail = null,
    SceneVersionInfo? Info = null, BindingSummary? Summary = null, string? CurrentVersion = null);

internal sealed partial class SceneWorkflowService(ModelJobStore jobs, SceneVersionStore scenes,
    ProjectStore projects, TemplateStore templates, BindingStore bindings)
{
    private const string InvalidSceneId = "sceneId 需为 1–64 位小写字母、数字或 . _ -。";
    private const string MissingVersion = "场景版本不存在。";

    public async Task<SceneImportOutcome> ImportAsync(string code, SceneImportCommand command, string actor,
        CancellationToken cancellationToken)
    {
        var project = ProjectStore.NormalizeCode(code);
        JsonObject document;
        string? sourceJobId = null;
        var sceneId = command.SceneId;
        if (!string.IsNullOrWhiteSpace(command.JobId))
        {
            var job = await jobs.GetAsync(project, command.JobId, cancellationToken);
            if (job is null) return new(SceneImportStatus.MissingJob, "作业不存在。");
            if (job.Status != ModelJobStatus.Succeeded)
                return new(SceneImportStatus.UnfinishedJob, $"作业状态为 {job.Status}，只有成功的作业可以导入。");
            var output = job.OutputJson is null ? null : JsonNode.Parse(job.OutputJson) as JsonObject;
            if (output?["quality"]?["blocking"]?.GetValue<bool>() == true)
                return new(SceneImportStatus.BlockingQuality, "作业质量清单存在阻断项，需补录后重新解析。",
                    Quality: output["quality"]);
            if (output?["sceneDocument"] is not JsonObject scene)
                return new(SceneImportStatus.MissingJobDocument, "作业产出中没有场景文档。");
            document = (JsonObject)scene.DeepClone();
            sourceJobId = job.Id;
            sceneId ??= scene["sceneId"]?.GetValue<string>();
        }
        else if (command.SceneDocument is JsonObject provided)
        {
            document = (JsonObject)provided.DeepClone();
            sceneId ??= document["sceneId"]?.GetValue<string>();
        }
        else
        {
            return new(SceneImportStatus.MissingSource, "请提供 jobId 或 sceneDocument。");
        }

        var report = SceneDocumentValidator.Validate(document, project).Report;
        if (report.Status == "fail")
            return new(SceneImportStatus.InvalidDocument, "场景文档未通过校验，未写入草稿。", Validation: report);
        var targetSceneId = NormalizeSceneId(sceneId);
        if (!SceneIdPattern().IsMatch(targetSceneId))
            return new(SceneImportStatus.InvalidSceneId, InvalidSceneId);

        var info = await scenes.ImportAsync(project, targetSceneId, document.ToJsonString(),
            command.Version, command.ParentVersion, sourceJobId, report.Summary.Objects, actor, cancellationToken);
        return new(SceneImportStatus.Imported, Info: info, Validation: report);
    }

    public async Task<SceneImportOutcome> ImportTemplateAsync(string code, string? sceneId, string actor,
        CancellationToken cancellationToken)
    {
        var project = ProjectStore.NormalizeCode(code);
        var record = await projects.GetAsync(project, cancellationToken);
        if (record is null) return new(SceneImportStatus.MissingProject, "项目不存在。");
        var targetSceneId = NormalizeSceneId(sceneId);
        if (!SceneIdPattern().IsMatch(targetSceneId))
            return new(SceneImportStatus.InvalidSceneId, InvalidSceneId);

        var loaded = TemplateSceneLoader.TryLoad(templates, project, record.Template, targetSceneId);
        if (loaded is null)
            return new(SceneImportStatus.MissingTemplateDocument, "当前项目关联的模板未提供等价场景文档。");

        var report = SceneDocumentValidator.Validate(loaded.Document, project).Report;
        if (report.Status == "fail")
            return new(SceneImportStatus.InvalidDocument, "模板场景文档未通过校验。", Validation: report);

        var info = await scenes.ImportAsync(project, targetSceneId, loaded.Document.ToJsonString(),
            null, null, null, report.Summary.Objects, actor, cancellationToken);
        return new(SceneImportStatus.Imported, Info: info, Validation: report);
    }

    public async Task<ScenePublishOutcome> PublishAsync(string code, string version, string? sceneId,
        string? expectPublished, bool? allowUnbound, string actor, CancellationToken cancellationToken)
    {
        var project = ProjectStore.NormalizeCode(code);
        var target = NormalizeSceneId(sceneId);
        var found = await scenes.GetAsync(project, target, version, cancellationToken);
        if (found is null) return new(ScenePublishStatus.MissingVersion, MissingVersion);

        if (!string.IsNullOrWhiteSpace(expectPublished))
        {
            var current = await scenes.GetPublishedAsync(project, target, cancellationToken);
            var currentVersion = current?.Info.Version ?? "";
            if (!string.Equals(currentVersion, expectPublished, StringComparison.Ordinal))
                return new(ScenePublishStatus.UnexpectedVersion, "当前发布版本与预期不一致，请刷新后重试。",
                    CurrentVersion: currentVersion);
        }

        var document = (JsonObject)JsonNode.Parse(found.Value.DocJson)!;
        var summary = Summarize(document, await bindings.ListAsync(project, target, cancellationToken));
        if (!summary.ReadyToPublish)
            return new(ScenePublishStatus.UnreadyBindings, "绑定未核对完成：存在冲突或跨层设备未绑定。", Summary: summary);
        if (summary.Unbound > 0 && allowUnbound != true)
            return new(ScenePublishStatus.UnreadyBindings,
                $"仍有 {summary.Unbound} 个对象未绑定；静态/占位对象需显式确认后发布。", Summary: summary);

        var info = await scenes.PublishAsync(project, target, version, actor, cancellationToken);
        return info is null
            ? new(ScenePublishStatus.MissingVersion, MissingVersion)
            : new(ScenePublishStatus.Published, Info: info, Summary: summary);
    }

    public async Task<(string Version, BindingSummary Summary)?> SummarizeBindingsAsync(string code,
        string? sceneId, string? version, CancellationToken cancellationToken)
    {
        var project = ProjectStore.NormalizeCode(code);
        var target = NormalizeSceneId(sceneId);
        var scene = await ResolveSceneAsync(scenes, project, target, version, cancellationToken);
        if (scene is null) return null;
        var summary = Summarize(scene.Value.Document, await bindings.ListAsync(project, target, cancellationToken));
        return (scene.Value.Version, summary);
    }

    public async Task<(ObjectBinding Binding, BindingSummary? Summary)?> SaveBindingAsync(string code,
        string objectId, string? sceneId, BindingRequest request, string actor, CancellationToken cancellationToken)
    {
        var project = ProjectStore.NormalizeCode(code);
        var target = NormalizeSceneId(sceneId);
        var scene = await ResolveSceneAsync(scenes, project, target, null, cancellationToken);
        if (scene is not null && !scene.Value.Document["objects"]!.AsArray()
                .Any(node => node?["id"]?.GetValue<string>() == objectId))
            return null;

        var binding = await bindings.UpsertAsync(project, target, objectId, request, actor, cancellationToken);
        var summary = scene is null
            ? null
            : Summarize(scene.Value.Document, await bindings.ListAsync(project, target, cancellationToken));
        return (binding, summary);
    }

    internal static async Task<(string Version, JsonObject Document)?> ResolveSceneAsync(SceneVersionStore store,
        string project, string sceneId, string? version, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(version))
        {
            var exact = await store.GetAsync(project, sceneId, version.Trim(), cancellationToken);
            return exact is null
                ? null
                : (exact.Value.Info.Version, (JsonObject)JsonNode.Parse(exact.Value.DocJson)!);
        }
        var published = await store.GetPublishedAsync(project, sceneId, cancellationToken);
        if (published is not null)
            return (published.Value.Info.Version, (JsonObject)JsonNode.Parse(published.Value.DocJson)!);
        var versions = await store.ListAsync(project, sceneId, cancellationToken);
        if (versions.Count == 0) return null;
        var latest = await store.GetAsync(project, sceneId, versions[0].Version, cancellationToken);
        return latest is null ? null : (latest.Value.Info.Version, (JsonObject)JsonNode.Parse(latest.Value.DocJson)!);
    }

    private static BindingSummary Summarize(JsonObject document, IReadOnlyList<ObjectBinding> bindings)
    {
        var byObject = bindings.ToDictionary(item => item.ObjectId, StringComparer.OrdinalIgnoreCase);
        var objects = document["objects"]?.AsArray() ?? [];
        var unbound = new List<string>();
        var crossFloor = new List<string>();
        var crossFloorUnbound = new List<string>();
        var bound = 0;
        foreach (var node in objects)
        {
            if (node is not JsonObject item) continue;
            var id = item["id"]?.GetValue<string>() ?? "";
            var boundItem = byObject.ContainsKey(id);
            if (boundItem) bound += 1; else if (id.Length > 0) unbound.Add(id);
            if (item["floor"]?.GetValue<string>() == "*")
            {
                crossFloor.Add(id);
                if (!boundItem) crossFloorUnbound.Add(id);
            }
        }
        var conflicts = bindings.Count(item => item.Status == "conflict");
        var confirmed = bindings.Count(item => item.Status == "confirmed");
        return new BindingSummary(objects.Count, bound, unbound.Count, confirmed, conflicts,
            unbound, crossFloor, crossFloorUnbound);
    }

    private static string NormalizeSceneId(string? sceneId) =>
        string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex SceneIdPattern();
}
