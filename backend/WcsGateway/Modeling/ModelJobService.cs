using System.Text.Json.Nodes;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

internal sealed record WorkerResult(ModelJob Job, ModelJobCompletion Completion, JsonObject? Validation);

internal sealed class ModelJobService(ModelJobStore jobs, ModelAssetStore assets, ProjectStore projects,
    ProjectPhotoConfigStore photoConfigs, SceneVersionStore scenes)
{
    public async Task<ModelJob?> SubmitAsync(string project, string? assetId, string? requestedKind,
        JsonNode? input, string actor, CancellationToken token)
    {
        if (await projects.GetAsync(project, token) is null) return null;
        if (!string.IsNullOrWhiteSpace(assetId) && await assets.GetAsync(project, assetId, token) is null)
            throw new ArgumentException("资产不存在或不属于该项目。");

        var kind = (requestedKind ?? "dxf.parse").Trim().ToLowerInvariant();
        if (kind.StartsWith("photo.", StringComparison.Ordinal))
        {
            if (kind != "photo.calibrate") throw new ArgumentException("不支持的照片作业类型。");
            input = await PreparePhotoInputAsync(project, assetId, input as JsonObject, requirePhotoSpace: false, token);
        }
        return await jobs.CreateAsync(project, assetId, kind, input?.ToJsonString(), actor, token);
    }

    public async Task<ModelJob> SubmitPhotoAsync(string project, JsonObject body, string actor, CancellationToken token)
    {
        var assetId = PhotoString(body, "photoAssetId");
        var input = await PreparePhotoInputAsync(project, assetId, body, requirePhotoSpace: true, token);
        return await jobs.CreateAsync(project, assetId, "photo.calibrate", input.ToJsonString(), actor, token);
    }

    public async Task<(ModelJob Job, ModelAsset? Asset)?> ClaimAsync(string? worker, CancellationToken token)
    {
        var job = await jobs.ClaimAsync(worker ?? "worker", token);
        if (job is null) return null;
        var asset = job.AssetId is null ? null : await assets.GetAsync(job.ProjectCode, job.AssetId, token);
        return (job, asset);
    }

    public async Task<WorkerResult?> CompleteAsync(string id, string? worker, string? requestedStatus,
        int? progress, string? stage, JsonNode? output, JsonNode? error, CancellationToken token)
    {
        var job = await jobs.GetByIdAsync(id, token);
        if (job is null) return null;

        var status = string.IsNullOrWhiteSpace(requestedStatus) ? ModelJobStatus.Succeeded : requestedStatus;
        JsonObject? validation = null;
        // 作业状态只有在场景校验通过后才允许成功。
        if (status == ModelJobStatus.Succeeded && output?["sceneDocument"] is JsonNode scene)
        {
            var validated = SceneDocumentValidator.Validate(scene, job.ProjectCode);
            validation = SceneVersionStore.ValidationJson(validated.Report);
            if (validated.Report.Status == "fail")
            {
                status = ModelJobStatus.Failed;
                error = new JsonObject
                {
                    ["code"] = "SCENE_VALIDATION_FAILED",
                    ["detail"] = "场景文档未通过校验,未写入草稿。",
                    ["validation"] = validation
                };
                output = null;
            }
        }

        var completion = await jobs.CompleteAsync(id, worker ?? "worker", status,
            progress ?? (status == ModelJobStatus.Succeeded ? 100 : 0), stage,
            output?.ToJsonString(), error?.ToJsonString(), token);
        var updated = await jobs.GetByIdAsync(id, token);
        return updated is null ? null : new WorkerResult(updated, completion, validation);
    }

    private async Task<JsonObject> PreparePhotoInputAsync(string project, string? assetId, JsonObject? body,
        bool requirePhotoSpace, CancellationToken token)
    {
        var config = await photoConfigs.GetAsync(project, token);
        if (!config.Enabled) throw new ArgumentException("该项目已关闭照片功能。");
        if (body is null) throw new ArgumentException("照片标定输入必须是 JSON 对象。");
        if (string.IsNullOrWhiteSpace(assetId) || await assets.GetAsync(project, assetId, token) is not { Kind: "photo" })
            throw new ArgumentException("照片不存在或不属于该项目。");
        if (PhotoString(body, "photoAssetId") is { Length: > 0 } requestedAsset && requestedAsset != assetId)
            throw new ArgumentException("照片 ID 与作业关联资产不一致。");
        var sceneId = PhotoString(body, "sceneId");
        var version = PhotoString(body, "sceneVersion");
        if (sceneId.Length is < 1 or > 64 || version.Length is < 1 or > 64 ||
            await scenes.GetAsync(project, sceneId, version, token) is null)
            throw new ArgumentException("请选择该项目下已保存的具体场景版本。");
        if (body["image"] is not JsonObject image || PhotoNumber(image, "width") is not { } width ||
            PhotoNumber(image, "height") is not { } height || width is < 1 or > 50000 || height is < 1 or > 50000 ||
            width != Math.Truncate(width) || height != Math.Truncate(height))
            throw new ArgumentException("请提供照片显示尺寸（正整数 width/height）。");
        if (requirePhotoSpace && PhotoString(image, "pixelSpace") != "exif-oriented")
            throw new ArgumentException("新标定必须使用 EXIF 方向归一后的照片像素坐标。");
        ValidatePhotoPoints(body["solvePoints"], config.MinAnchorCount, "求解锚点", width, height, requirePhotoSpace);
        ValidatePhotoPoints(body["validatePoints"], config.MinValidationCount, "独立验证点", width, height, requirePhotoSpace);
        var result = (JsonObject)body.DeepClone();
        result["projectCode"] = project;
        result["photoAssetId"] = assetId;
        result["tolerance"] = new JsonObject
        {
            ["minAnchorCount"] = config.MinAnchorCount, ["minValidationCount"] = config.MinValidationCount,
            ["maxMedianPx"] = config.MaxMedianPx, ["maxP95Px"] = config.MaxP95Px,
            ["referenceWidth"] = ProjectPhotoConfig.ReferenceWidth
        };
        return result;
    }

    private static void ValidatePhotoPoints(JsonNode? node, int minimum, string label,
        double width, double height, bool bounds)
    {
        if (node is not JsonArray points || points.Count < minimum || points.Count > 100)
            throw new ArgumentException($"{label}需为 {minimum}–100 个。");
        foreach (var point in points)
        {
            if (point is not JsonObject item || item["pixel"] is not JsonArray pixel || pixel.Count != 2 ||
                item["world"] is not JsonArray world || world.Count != 3 ||
                pixel.Concat(world).Any(value => value is not JsonValue number || !number.TryGetValue<double>(out var parsed) || !double.IsFinite(parsed)))
                throw new ArgumentException($"{label}必须包含有限数值 pixel:[u,v] 和 world:[x,y,z]。");
            if (bounds && (pixel[0]!.GetValue<double>() < 0 || pixel[0]!.GetValue<double>() > width ||
                           pixel[1]!.GetValue<double>() < 0 || pixel[1]!.GetValue<double>() > height))
                throw new ArgumentException($"{label}的像素坐标超出照片边界。");
        }
    }

    internal static string PhotoString(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result.Trim() : "";

    internal static double? PhotoNumber(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
}
