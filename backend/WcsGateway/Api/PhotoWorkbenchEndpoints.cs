using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using WcsGateway.Data;
using WcsGateway.Modeling;

namespace WcsGateway.Api;

public static partial class ModelingEndpoints
{
    private static void MapPhotoWorkbenchEndpoints(IEndpointRouteBuilder endpoints)
    {
        var configs = endpoints.MapGroup("/api/projects/{code}/photo-config")
            .RequireAuthorization(PlatformPolicies.Engineer);
        configs.MapGet("", async (string code, ProjectStore projects, ProjectPhotoConfigStore configs,
            CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            if (await projects.GetAsync(project, token) is null) return Results.NotFound(new { detail = "项目不存在。" });
            return Results.Ok(await configs.GetAsync(project, token));
        });
        configs.MapPut("", async (string code, ProjectPhotoConfig request, HttpContext context, ProjectStore projects,
            ProjectPhotoConfigStore configs, PlatformOptions platform, CancellationToken token) =>
        {
            if (!platform.IsWorkbench) return Results.NotFound();
            var project = ProjectStore.NormalizeCode(code);
            if (await projects.GetAsync(project, token) is null) return Results.NotFound(new { detail = "项目不存在。" });
            return Results.Ok(await configs.SaveAsync(project, request, Actor(context), token));
        }).RequireAuthorization(PlatformPolicies.ManageProjects);

        var read = endpoints.MapGroup("/api/projects/{code}/modeling").RequireAuthorization(PlatformPolicies.ModelImport);
        var write = endpoints.MapGroup("/api/projects/{code}/modeling").RequireAuthorization(PlatformPolicies.ModelEdit)
            .RequireWorkbench();

        write.MapPost("/photo-jobs", async (string code, JsonObject body, HttpContext context, ModelAssetStore assets,
            SceneVersionStore scenes, ModelJobStore jobs, ProjectPhotoConfigStore configs, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var assetId = PhotoString(body, "photoAssetId");
            var input = await PreparePhotoJobAsync(project, assetId, body, assets, scenes, configs, true, token);
            var job = await jobs.CreateAsync(project, assetId, "photo.calibrate", input.ToJsonString(), Actor(context), token);
            return Results.Created($"/api/projects/{project}/modeling/jobs/{job.Id}", ToJobResponse(job));
        });

        read.MapGet("/photo-calibrations", async (string code, string? sceneId, string? sceneVersion,
            PhotoCalibrationStore store, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var records = await store.ListAsync(project, string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim(), token);
            return Results.Ok(records.Where(record => string.IsNullOrWhiteSpace(sceneVersion) || record.SceneVersion == sceneVersion)
                .Select(ToCalibrationResponse));
        });
        read.MapGet("/photo-calibrations/{id}", async (string code, string id, PhotoCalibrationStore store,
            CancellationToken token) => await store.GetAsync(ProjectStore.NormalizeCode(code), id, token) is { } record
                ? Results.Ok(ToCalibrationResponse(record)) : Results.NotFound(new { detail = "标定记录不存在。" }));

        write.MapPost("/photo-calibrations", async (string code, PhotoCalibrationRequest request, HttpContext context,
            ModelJobStore jobs, PhotoCalibrationStore store, ModelAssetStore assets, SceneVersionStore scenes,
            ProjectPhotoConfigStore configs, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var config = await configs.GetAsync(project, token);
            if (!config.Enabled) return Results.Conflict(new { detail = "该项目已关闭照片功能。" });
            var job = await jobs.GetAsync(project, request.JobId, token);
            if (job is null) return Results.NotFound(new { detail = "作业不存在。" });
            if (job.Kind != "photo.calibrate") return Results.BadRequest(new { detail = "该作业不是照片标定作业。" });
            if (job.Status != ModelJobStatus.Succeeded) return Results.Conflict(new { detail = "只有成功的作业可以保存标定。" });
            var output = ParseOutput(job.OutputJson ?? "") as JsonObject;
            var input = ParseOutput(job.InputJson ?? "") as JsonObject;
            if (output?["calibration"] is not JsonObject calibration || input is null)
                return Results.UnprocessableEntity(new { detail = "作业没有完整的输入和标定结果。" });
            var sceneId = PhotoString(input, "sceneId");
            var version = PhotoString(input, "sceneVersion");
            if (PhotoString(output, "sceneId") != sceneId || PhotoString(output, "sceneVersion") != version ||
                PhotoString(output, "photoAssetId") != job.AssetId ||
                (!string.IsNullOrWhiteSpace(request.SceneId) && request.SceneId != sceneId) ||
                (!string.IsNullOrWhiteSpace(request.SceneVersion) && request.SceneVersion != version))
                return Results.Conflict(new { detail = "标定结果的照片或场景版本与作业输入不一致。" });
            if (await assets.GetAsync(project, job.AssetId ?? "", token) is not { Kind: "photo" } ||
                await scenes.GetAsync(project, sceneId, version, token) is null)
                return Results.BadRequest(new { detail = "标定引用的照片或场景版本不存在。" });
            var previous = (await store.ListAsync(project, sceneId, token)).FirstOrDefault(record =>
                (ParseOutput(record.CalibrationJson) as JsonObject)?["sourceJobId"]?.ToString() == job.Id);
            if (previous is not null) return Results.Ok(ToCalibrationResponse(previous));
            var saved = (JsonObject)calibration.DeepClone();
            saved["sourceJobId"] = job.Id;
            saved["sceneId"] = sceneId;
            saved["sceneVersion"] = version;
            saved["photoAssetId"] = job.AssetId;
            var record = await store.SaveAsync(project, sceneId, version, job.AssetId, saved, Actor(context), token);
            return Results.Created($"/api/projects/{project}/modeling/photo-calibrations/{record.Id}", ToCalibrationResponse(record));
        });

        read.MapGet("/photo-evidence", async (string code, string calibrationId, PhotoCalibrationStore calibrations,
            PhotoEvidenceStore evidence, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            if (await calibrations.GetAsync(project, calibrationId, token) is null)
                return Results.NotFound(new { detail = "标定记录不存在。" });
            return Results.Ok((await evidence.ListAsync(project, calibrationId, token)).Select(item => ToEvidenceResponse(project, item)));
        });
        write.MapPost("/photo-evidence", async (string code, HttpContext context, PhotoCalibrationStore calibrations,
            PhotoEvidenceStore evidence, ModelAssetStore assets, SceneVersionStore scenes,
            ProjectPhotoConfigStore configs, CancellationToken token) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            if (!(await configs.GetAsync(project, token)).Enabled) return Results.Conflict(new { detail = "该项目已关闭照片功能。" });
            var form = await context.Request.ReadFormAsync(token);
            var calibration = await calibrations.GetAsync(project, form["calibrationId"].ToString(), token);
            if (calibration is null) return Results.NotFound(new { detail = "标定记录不存在。" });
            if (await scenes.GetAsync(project, calibration.SceneId, calibration.SceneVersion, token) is null)
                return Results.Conflict(new { detail = "标定所引用的场景版本不存在。" });
            var mode = form["mode"].ToString();
            if (mode is not ("overlay" or "split" or "photo" or "model")) return Results.BadRequest(new { detail = "无效的比对模式。" });
            if (!double.TryParse(form["opacity"], NumberStyles.Float, CultureInfo.InvariantCulture, out var opacity) ||
                !double.IsFinite(opacity) || opacity is < 0 or > 1) return Results.BadRequest(new { detail = "透明度范围为 0–1。" });
            var upload = form.Files.GetFile("file");
            if (upload is null || Path.GetExtension(upload.FileName).ToLowerInvariant() != ".png")
                return Results.BadRequest(new { detail = "请选择 PNG 格式证据截图。" });
            await using var content = upload.OpenReadStream();
            var asset = await assets.UploadAsync(project, "photo-evidence", upload.FileName, "image/png", content, Actor(context), token);
            var record = await evidence.SaveAsync(project, calibration, asset.Id, mode, opacity, Actor(context), token);
            return Results.Created($"/api/projects/{project}/modeling/assets/{asset.Id}/content", ToEvidenceResponse(project, record));
        }).WithMetadata(new RequestSizeLimitAttribute(120L * 1024 * 1024)).DisableAntiforgery();

        write.MapPost("/photo-corrections", ApplyPhotoCorrectionAsync);
    }

    private static async Task<IResult> ApplyPhotoCorrectionAsync(string code, PhotoCorrectionRequest request,
        HttpContext context, ProjectPhotoConfigStore configs, PhotoCalibrationStore calibrations,
        SceneVersionStore scenes, ModelAssetStore assets, CancellationToken token)
    {
        var project = ProjectStore.NormalizeCode(code);
        var config = await configs.GetAsync(project, token);
        if (!config.Enabled || !config.ManualCorrectionEnabled)
            return Results.Conflict(new { detail = "该项目未开放照片人工修正。" });
        if (request.IdempotencyKey is not { Length: >= 8 and <= 128 } ||
            request.Reason is not { Length: >= 1 and <= 500 } || string.IsNullOrWhiteSpace(request.Reason))
            return Results.BadRequest(new { detail = "请提供 8–128 字符幂等键和 1–500 字符修正依据。" });
        if (request.Field is not ("position.x" or "position.y" or "position.z" or "yawDeg" or
            "size.width" or "size.length" or "size.height") || !double.IsFinite(request.After))
            return Results.BadRequest(new { detail = "人工照片修正只允许有限的位置、朝向和尺寸数值。" });
        var calibration = await calibrations.GetAsync(project, request.CalibrationId, token);
        if (calibration is null) return Results.NotFound(new { detail = "标定记录不存在。" });
        if (calibration.SceneId != request.SceneId || calibration.SceneVersion != request.BaseVersion)
            return Results.Conflict(new { detail = "照片标定与修正基线不是同一场景版本，请重新配准。" });
        var data = ParseOutput(calibration.CalibrationJson) as JsonObject;
        var image = data?["image"] as JsonObject;
        var photo = await assets.GetAsync(project, calibration.PhotoAssetId ?? "", token);
        if (PhotoString(image, "pixelSpace") != "exif-oriented" || photo is not { Kind: "photo" } ||
            PhotoString(image, "originalHash") != $"sha256:{photo.Sha256}")
            return Results.UnprocessableEntity(new { detail = "此历史标定尚未核对真实照片像素与来源，请在照片工作台重新配准后修正。" });
        var validate = data?["validate"] as JsonObject;
        var solve = data?["solve"] as JsonObject;
        var referenceMedian = PhotoNumber(validate, "referenceMedianPx");
        var referenceP95 = PhotoNumber(validate, "referenceP95Px");
        if (referenceMedian is null && PhotoNumber(data?["image"] as JsonObject, "width") is { } width && width > 0)
        {
            referenceMedian = PhotoNumber(validate, "medianPx") * ProjectPhotoConfig.ReferenceWidth / width;
            referenceP95 = PhotoNumber(validate, "p95Px") * ProjectPhotoConfig.ReferenceWidth / width;
        }
        if (calibration.Status != "pass" || calibration.EvidenceLevel is not ("E1" or "E2") ||
            PhotoNumber(solve, "count") is not { } solveCount || solveCount < config.MinAnchorCount ||
            calibration.SampleCount < config.MinValidationCount || referenceMedian is null || referenceP95 is null ||
            referenceMedian > config.MaxMedianPx || referenceP95 > config.MaxP95Px)
            return Results.UnprocessableEntity(new { detail = "该标定未达到当前项目的几何修正证据门槛。" });
        {
            var requestHash = SceneVersionStore.Hash(JsonSerializer.Serialize(request));
            var existing = await scenes.FindChangesetAsync(project, request.SceneId, request.IdempotencyKey, token);
            if (existing is not null)
            {
                var report = ParseOutput(existing.ReportJson ?? "") as JsonObject;
                if (PhotoString(report, "requestHash") != requestHash)
                    return Results.Conflict(new { detail = "该幂等键已用于另一项操作。" });
                return Results.Ok(new { replayed = true, existing.ResultVersion, report });
            }
            var baseline = await scenes.GetAsync(project, request.SceneId, request.BaseVersion, token);
            if (baseline is null) return Results.NotFound(new { detail = "修正基线版本不存在。" });
            if (!await scenes.IsHeadAsync(project, request.SceneId, request.BaseVersion, token))
                return Results.Conflict(new { detail = "场景已有更新，请加载最新草稿并重新配准。" });
            var document = (JsonObject)JsonNode.Parse(baseline.Value.DocJson)!;
            var instance = (document["objects"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(item => PhotoString(item, "id") == request.ObjectId);
            if (instance is null) return Results.BadRequest(new { detail = "修正对象不存在。" });
            var visibleField = PhotoString(instance, "kind") switch
            {
                "rack" => request.Field is "position.x" or "position.y" or "position.z" or "yawDeg",
                "conveyor" => request.Field is "position.x" or "position.z" or "size.width" or "size.length",
                "crane" => request.Field is "position.x" or "position.y" or "position.z" or "yawDeg" or "size.height" or "size.length",
                "placeholder" => true,
                _ => false
            };
            if (!visibleField) return Results.BadRequest(new { detail = "该设备模板不使用此字段，不能创建不可见的照片修正。" });
            var fieldParts = request.Field.Split('.');
            var before = fieldParts.Length == 1 ? instance[request.Field] : instance[fieldParts[0]]?[fieldParts[1]];
            var actor = Actor(context);
            var change = new JsonObject
            {
                ["objectId"] = request.ObjectId, ["field"] = request.Field,
                ["before"] = before?.DeepClone(), ["after"] = request.After,
                ["evidenceRef"] = calibration.Id
            };
            var changeset = new JsonObject
            {
                ["schemaVersion"] = 1, ["projectCode"] = project, ["baseVersion"] = request.BaseVersion,
                ["changeSetId"] = $"photo-{Guid.NewGuid():N}", ["idempotencyKey"] = request.IdempotencyKey,
                ["author"] = actor, ["origin"] = "photo-manual", ["changes"] = new JsonArray(change),
                ["evidence"] = new JsonObject
                {
                    ["level"] = calibration.EvidenceLevel, ["calibrationId"] = calibration.Id,
                    ["photoAssetId"] = calibration.PhotoAssetId, ["reason"] = request.Reason,
                    ["confirmedBy"] = actor, ["confirmedAt"] = DateTimeOffset.UtcNow.ToString("O")
                }
            };
            var outcome = ChangeSetApplier.Apply(document, changeset, project);
            if (!outcome.Ok) return Results.UnprocessableEntity(new { detail = "变更集未通过校验。", report = ValidationJson(ValidationReport.Create("photo-correction", outcome.Issues, 0)) });
            var changedObject = (outcome.Document!["objects"] as JsonArray)!.OfType<JsonObject>()
                .First(item => PhotoString(item, "id") == request.ObjectId);
            changedObject["parameterEvidence"] ??= new JsonObject();
            changedObject["parameterEvidence"]![request.Field] = new JsonObject
            {
                ["source"] = "user_confirmed", ["evidenceId"] = calibration.Id,
                ["photoAssetId"] = calibration.PhotoAssetId, ["before"] = before?.DeepClone(),
                ["after"] = request.After, ["confirmedBy"] = actor, ["reason"] = request.Reason
            };
            var validated = SceneDocumentValidator.Validate(outcome.Document, project);
            if (validated.Report.Status == "fail")
                return Results.UnprocessableEntity(new { detail = "修正后的场景未通过校验。", report = ValidationJson(validated.Report) });
            var applied = ValidationJson(ValidationReport.Create("photo-correction", outcome.Issues, validated.Report.Summary.Objects));
            applied["requestHash"] = requestHash;
            applied["changeSet"] = changeset;
            var committed = await scenes.CommitPhotoChangeAsync(project, request.SceneId, request.BaseVersion,
                outcome.Document!, request.IdempotencyKey, PhotoString(changeset, "changeSetId"), requestHash, applied, actor, token);
            if (committed.Conflict is not null) return Results.Conflict(new { detail = committed.Conflict });
            if (committed.Replayed) return Results.Ok(new { replayed = true, committed.ResultVersion, report = ParseOutput(committed.ReportJson) });
            return Results.Created($"/api/projects/{project}/modeling/scenes/{committed.ResultVersion}?sceneId={request.SceneId}",
                new { info = ToSceneResponse(committed.Info!), applied = outcome.Applied, report = ParseOutput(committed.ReportJson), validation = ValidationJson(validated.Report) });
        }
    }

    private static async Task<JsonObject> PreparePhotoJobAsync(string project, string? assetId, JsonObject? body,
        ModelAssetStore assets, SceneVersionStore scenes, ProjectPhotoConfigStore configs, bool requirePhotoSpace,
        CancellationToken token)
    {
        var config = await configs.GetAsync(project, token);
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

    private static void ValidatePhotoPoints(JsonNode? node, int minimum, string label, double width, double height, bool bounds)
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

    private static string PhotoString(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result.Trim() : "";

    private static double? PhotoNumber(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;

    private static object ToEvidenceResponse(string project, PhotoEvidenceRecord record) => new
    {
        record.Id, record.CalibrationId, record.SceneId, record.SceneVersion, record.AssetId, record.Mode, record.Opacity,
        record.CreatedBy, record.CreatedAt, source = "client-render",
        contentUrl = $"/api/projects/{project}/modeling/assets/{record.AssetId}/content"
    };
}

public sealed record PhotoCorrectionRequest(string CalibrationId, string SceneId, string BaseVersion,
    string ObjectId, string Field, double After, string Reason, string IdempotencyKey);
