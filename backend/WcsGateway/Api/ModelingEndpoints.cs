using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using WcsGateway.Data;
using WcsGateway.Modeling;

namespace WcsGateway.Api;

/// <summary>
/// CAD 建模的最小服务面(P1-05):资产上传/受控下载、作业创建/查询/取消、Worker 领取与回传。
/// 权限:读取与上传 model:import,作业修改 model:edit;上传与作业变更只在 Workbench 开放,
/// Runtime 一律 404,与连接配置变更同一约束。Worker 用共享令牌鉴权,不占用户会话。
/// </summary>
public static partial class ModelingEndpoints
{
    public static IEndpointRouteBuilder MapModelingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var read = endpoints.MapGroup("/api/projects/{code}/modeling")
            .RequireAuthorization(PlatformPolicies.ModelImport);

        read.MapGet("/assets", async (string code, ModelAssetStore assets, CancellationToken cancellationToken) =>
            Results.Ok((await assets.ListAsync(ProjectStore.NormalizeCode(code), cancellationToken))
                .Select(ToAssetResponse)));

        read.MapGet("/assets/{id}/content", async (string code, string id, ModelAssetStore assets,
            HttpContext context, CancellationToken cancellationToken) =>
        {
            var asset = await assets.GetAsync(ProjectStore.NormalizeCode(code), id, cancellationToken);
            if (asset is null) return Results.NotFound(new { detail = "资产不存在。" });
            var path = assets.ResolvePath(asset);
            if (path is null) return Results.NotFound(new { detail = "资产文件缺失,请重新上传。" });
            context.Response.Headers.ContentDisposition =
                $"attachment; filename*=UTF-8''{Uri.EscapeDataString(asset.DisplayName)}";
            return Results.File(path, string.IsNullOrWhiteSpace(asset.ContentType)
                ? "application/octet-stream" : asset.ContentType);
        });

        read.MapGet("/jobs", async (string code, int? take, ModelJobStore jobs, CancellationToken cancellationToken) =>
            Results.Ok((await jobs.ListAsync(ProjectStore.NormalizeCode(code), take ?? 50, cancellationToken))
                .Select(ToJobResponse)));

        read.MapGet("/jobs/{id}", async (string code, string id, ModelJobStore jobs,
            CancellationToken cancellationToken) =>
            await jobs.GetAsync(ProjectStore.NormalizeCode(code), id, cancellationToken) is { } job
                ? Results.Ok(ToJobResponse(job))
                : Results.NotFound(new { detail = "作业不存在。" }));

        // 作业完整产出（场景文档 / 标定结果 / 报告都在这里）：前端按作业类型取用。
        read.MapGet("/jobs/{id}/output", async (string code, string id, ModelJobStore jobs,
            CancellationToken cancellationToken) =>
        {
            var job = await jobs.GetAsync(ProjectStore.NormalizeCode(code), id, cancellationToken);
            if (job?.OutputJson is null) return Results.NotFound(new { detail = "作业尚无产出。" });
            return Results.Json(JsonNode.Parse(job.OutputJson));
        });

        // 作业产出的场景文档:供前端草稿预览直接 loadSceneDocument(url) 使用。
        read.MapGet("/jobs/{id}/scene", async (string code, string id, ModelJobStore jobs,
            CancellationToken cancellationToken) =>
        {
            var job = await jobs.GetAsync(ProjectStore.NormalizeCode(code), id, cancellationToken);
            if (job?.OutputJson is null) return Results.NotFound(new { detail = "作业尚无产出。" });
            var scene = ParseOutput(job.OutputJson)?["sceneDocument"];
            return scene is null
                ? Results.NotFound(new { detail = "作业产出中没有场景文档。" })
                : Results.Json(scene);
        });

        var write = endpoints.MapGroup("/api/projects/{code}/modeling")
            .RequireAuthorization(PlatformPolicies.ModelEdit).RequireWorkbench();

        write.MapPost("/assets", async (string code, HttpContext context, ModelAssetStore assets,
                ProjectStore projects, ProjectPhotoConfigStore photoConfigs, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                if (await projects.GetAsync(project, cancellationToken) is null)
                    return Results.NotFound(new { detail = "项目不存在。" });
                var form = await context.Request.ReadFormAsync(cancellationToken);
                var upload = form.Files.GetFile("file");
                if (upload is null || upload.Length == 0)
                    return Results.BadRequest(new { detail = "请选择要上传的资产文件。" });
                var kind = form["kind"].ToString().Trim().ToLowerInvariant();
                if ((kind is "photo" or "photo-evidence") && !(await photoConfigs.GetAsync(project, cancellationToken)).Enabled)
                    return Results.Conflict(new { detail = "该项目已关闭照片功能。" });
                await using var content = upload.OpenReadStream();
                try
                {
                    var asset = await assets.UploadAsync(project, string.IsNullOrWhiteSpace(kind) ? "dxf" : kind,
                        upload.FileName, upload.ContentType, content, Actor(context), cancellationToken);
                    return Results.Created(
                        $"/api/projects/{project}/modeling/assets/{asset.Id}", ToAssetResponse(asset));
                }
                catch (ArgumentException exception)
                {
                    // 格式、大小、资产数量上限等输入错误统一回 400，前端能直接展示原因。
                    return Results.BadRequest(new { detail = exception.Message });
                }
            })
            .WithMetadata(new RequestSizeLimitAttribute(120L * 1024 * 1024))
            .DisableAntiforgery();

        write.MapPost("/jobs", async (string code, ModelJobRequest request, HttpContext context,
                ModelJobStore jobs, ModelAssetStore assets, ProjectStore projects,
                ProjectPhotoConfigStore photoConfigs, SceneVersionStore scenes,
                CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                if (await projects.GetAsync(project, cancellationToken) is null)
                    return Results.NotFound(new { detail = "项目不存在。" });
                if (!string.IsNullOrWhiteSpace(request.AssetId) &&
                    await assets.GetAsync(project, request.AssetId, cancellationToken) is null)
                    return Results.BadRequest(new { detail = "资产不存在或不属于该项目。" });
                try
                {
                    var kind = (request.Kind ?? "dxf.parse").Trim().ToLowerInvariant();
                    var input = request.Input;
                    if (kind.StartsWith("photo.", StringComparison.Ordinal))
                    {
                        if (kind != "photo.calibrate") return Results.BadRequest(new { detail = "不支持的照片作业类型。" });
                        input = await PreparePhotoJobAsync(project, request.AssetId, input as JsonObject,
                            assets, scenes, photoConfigs, false, cancellationToken);
                    }
                    var job = await jobs.CreateAsync(project, request.AssetId, kind,
                        input?.ToJsonString(), Actor(context), cancellationToken);
                    return Results.Created($"/api/projects/{project}/modeling/jobs/{job.Id}", ToJobResponse(job));
                }
                catch (ArgumentException exception)
                {
                    // 作业类型、输入长度、照片作业前置条件等输入错误回 400 而不是 500。
                    return Results.BadRequest(new { detail = exception.Message });
                }
            });

        write.MapPost("/jobs/{id}/cancel", async (string code, string id, ModelJobStore jobs,
                CancellationToken cancellationToken) =>
            await jobs.CancelAsync(ProjectStore.NormalizeCode(code), id, cancellationToken) is { } job
                ? Results.Ok(ToJobResponse(job))
                : Results.NotFound(new { detail = "作业不存在。" }));

        // ---------- 场景版本（P2-09） ----------
        var scenes = endpoints.MapGroup("/api/projects/{code}/modeling/scenes")
            .RequireAuthorization(PlatformPolicies.ModelImport);

        scenes.MapGet("", async (string code, string? sceneId, SceneVersionStore store,
            CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            if (!string.IsNullOrWhiteSpace(sceneId))
                return Results.Ok((await store.ListAsync(project, sceneId.Trim(), cancellationToken))
                    .Select(ToSceneResponse));
            // 未指定场景时列出该项目所有场景的最新版本摘要，避免要求调用方先知道 sceneId。
            var all = new List<object>();
            foreach (var id in await store.ListSceneIdsAsync(project, cancellationToken))
                all.AddRange((await store.ListAsync(project, id, cancellationToken)).Select(ToSceneResponse));
            return Results.Ok(all);
        });

        // 场景下拉只需要 ID 列表：避免为了几个 ID 把每个场景的全部版本摘要都拉回前端。
        // 字面量路由优先于 /{version}，版本号不会取 "ids" 这类值。
        scenes.MapGet("/ids", async (string code, SceneVersionStore store,
            CancellationToken cancellationToken) =>
            Results.Ok(await store.ListSceneIdsAsync(ProjectStore.NormalizeCode(code), cancellationToken)));

        scenes.MapGet("/{version}", async (string code, string version, string? sceneId, SceneVersionStore store,
            CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
            var found = await store.GetAsync(project, target, version, cancellationToken);
            return found is null
                ? Results.NotFound(new { detail = "场景版本不存在。" })
                : Results.Json(new
                {
                    info = ToSceneResponse(found.Value.Info),
                    sceneDocument = JsonNode.Parse(found.Value.DocJson)
                });
        });

        // Runtime 渲染只读已发布版本：客户角色可读，但拿不到草稿。
        endpoints.MapGet("/api/projects/{code}/modeling/scenes/published",
            async (string code, string? sceneId, SceneVersionStore store, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                var found = await store.GetPublishedAsync(project, target, cancellationToken);
                return found is null
                    ? Results.NotFound(new { detail = "尚未发布场景版本。" })
                    : Results.Json(new
                    {
                        info = ToSceneResponse(found.Value.Info),
                        sceneDocument = JsonNode.Parse(found.Value.DocJson)
                    });
            }).RequireAuthorization(PlatformPolicies.Viewer);

        // 从作业产出导入为不可变草稿：作业必须成功，且质量清单不能有阻断项。
        write.MapPost("/import", async (string code, SceneImportRequest request, HttpContext context,
                ModelJobStore jobs, SceneVersionStore store, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                JsonObject document;
                string? sourceJobId = null;
                var sceneId = request.SceneId;
                if (!string.IsNullOrWhiteSpace(request.JobId))
                {
                    var job = await jobs.GetAsync(project, request.JobId, cancellationToken);
                    if (job is null) return Results.NotFound(new { detail = "作业不存在。" });
                    if (job.Status != ModelJobStatus.Succeeded)
                        return Results.Conflict(new { detail = $"作业状态为 {job.Status}，只有成功的作业可以导入。" });
                    var output = job.OutputJson is null ? null : JsonNode.Parse(job.OutputJson) as JsonObject;
                    if (output?["quality"]?["blocking"]?.GetValue<bool>() == true)
                        return Results.UnprocessableEntity(new
                        {
                            detail = "作业质量清单存在阻断项，需补录后重新解析。",
                            quality = output["quality"]
                        });
                    if (output?["sceneDocument"] is not JsonObject scene)
                        return Results.UnprocessableEntity(new { detail = "作业产出中没有场景文档。" });
                    document = (JsonObject)scene.DeepClone();
                    sourceJobId = job.Id;
                    sceneId ??= scene["sceneId"]?.GetValue<string>();
                }
                else if (request.SceneDocument is JsonObject provided)
                {
                    document = (JsonObject)provided.DeepClone();
                    sceneId ??= document["sceneId"]?.GetValue<string>();
                }
                else
                {
                    return Results.BadRequest(new { detail = "请提供 jobId 或 sceneDocument。" });
                }

                var validated = SceneDocumentValidator.Validate(document, project);
                if (validated.Report.Status == "fail")
                    return Results.UnprocessableEntity(new
                    {
                        detail = "场景文档未通过校验，未写入草稿。",
                        validation = ValidationJson(validated.Report)
                    });
                var targetSceneId = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                if (!SceneIdPattern().IsMatch(targetSceneId))
                    return Results.BadRequest(new { detail = "sceneId 需为 1–64 位小写字母、数字或 . _ -。" });

                var info = await store.ImportAsync(project, targetSceneId, document.ToJsonString(),
                    request.Version, request.ParentVersion, sourceJobId, validated.Report.Summary.Objects,
                    Actor(context), cancellationToken);
                return Results.Created(
                    $"/api/projects/{project}/modeling/scenes/{info.Version}?sceneId={targetSceneId}",
                    new { info = ToSceneResponse(info), validation = ValidationJson(validated.Report) });
            });

        // 从项目关联模板的等价 scene.json 导入一版初始草稿（无需另跑 DXF 解析即可绑定/提问/提案）。
        write.MapPost("/scenes/import-template", async (string code, string? sceneId, HttpContext context,
                ProjectStore projects, TemplateStore templates, SceneVersionStore store,
                CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var record = await projects.GetAsync(project, cancellationToken);
                if (record is null) return Results.NotFound(new { detail = "项目不存在。" });
                var targetSceneId = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                if (!SceneIdPattern().IsMatch(targetSceneId))
                    return Results.BadRequest(new { detail = "sceneId 需为 1–64 位小写字母、数字或 . _ -。" });

                var loaded = TemplateSceneLoader.TryLoad(templates, project, record.Template, targetSceneId);
                if (loaded is null)
                    return Results.NotFound(new { detail = "当前项目关联的模板未提供等价场景文档。" });

                var validated = SceneDocumentValidator.Validate(loaded.Document, project);
                if (validated.Report.Status == "fail")
                    return Results.UnprocessableEntity(new
                    {
                        detail = "模板场景文档未通过校验。",
                        validation = ValidationJson(validated.Report)
                    });

                var info = await store.ImportAsync(project, targetSceneId, loaded.Document.ToJsonString(),
                    null, null, null, validated.Report.Summary.Objects, Actor(context), cancellationToken);
                return Results.Created(
                    $"/api/projects/{project}/modeling/scenes/{info.Version}?sceneId={targetSceneId}",
                    new { info = ToSceneResponse(info), validation = ValidationJson(validated.Report) });
            });

        // 发布门禁：冲突与跨层未绑定一律阻断；未绑定的静态对象需显式 allowUnbound 才能发布。
        write.MapPost("/scenes/{version}/publish", async (string code, string version, string? sceneId,
                string? expectPublished, bool? allowUnbound, HttpContext context,
                SceneVersionStore store, BindingStore bindings, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                var found = await store.GetAsync(project, target, version, cancellationToken);
                if (found is null) return Results.NotFound(new { detail = "场景版本不存在。" });

                if (!string.IsNullOrWhiteSpace(expectPublished))
                {
                    var current = await store.GetPublishedAsync(project, target, cancellationToken);
                    var currentVersion = current?.Info.Version ?? "";
                    if (!string.Equals(currentVersion, expectPublished, StringComparison.Ordinal))
                        return Results.Conflict(new
                        {
                            detail = "当前发布版本与预期不一致，请刷新后重试。",
                            expected = expectPublished,
                            published = currentVersion
                        });
                }

                var document = (JsonObject)JsonNode.Parse(found.Value.DocJson)!;
                var summary = Summarize(document, await bindings.ListAsync(project, target, cancellationToken));
                if (!summary.ReadyToPublish)
                    return Results.Conflict(new
                    {
                        detail = "绑定未核对完成：存在冲突或跨层设备未绑定。",
                        summary
                    });
                if (summary.Unbound > 0 && allowUnbound != true)
                    return Results.Conflict(new
                    {
                        detail = $"仍有 {summary.Unbound} 个对象未绑定；静态/占位对象需显式确认后发布。",
                        summary
                    });

                var info = await store.PublishAsync(project, target, version, Actor(context), cancellationToken);
                return info is null
                    ? Results.NotFound(new { detail = "场景版本不存在。" })
                    : Results.Ok(new { info = ToSceneResponse(info), summary });
            }).RequireAuthorization(PlatformPolicies.ModelPublish);

        // ---------- 设备绑定（P3-04） ----------
        var bindingRead = endpoints.MapGroup("/api/projects/{code}/modeling/bindings")
            .RequireAuthorization(PlatformPolicies.ModelImport);

        bindingRead.MapGet("", async (string code, string? sceneId, BindingStore bindings,
            CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
            return Results.Ok((await bindings.ListAsync(project, target, cancellationToken))
                .Select(ToBindingResponse));
        });

        bindingRead.MapGet("/summary", async (string code, string? sceneId, string? version,
            SceneVersionStore store, BindingStore bindings, CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
            var scene = await ResolveSceneAsync(store, project, target, version, cancellationToken);
            if (scene is null) return Results.NotFound(new { detail = "尚无场景版本。" });
            var summary = Summarize(scene.Value.Document,
                await bindings.ListAsync(project, target, cancellationToken));
            return Results.Ok(new { version = scene.Value.Version, summary });
        });

        var bindingWrite = endpoints.MapGroup("/api/projects/{code}/modeling/bindings")
            .RequireAuthorization(PlatformPolicies.ModelEdit).RequireWorkbench();

        bindingWrite.MapPut("/{objectId}", async (string code, string objectId, string? sceneId,
                BindingRequest request, HttpContext context, BindingStore bindings,
                SceneVersionStore store, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                var scene = await ResolveSceneAsync(store, project, target, null, cancellationToken);
                if (scene is not null && !scene.Value.Document["objects"]!.AsArray()
                        .Any(node => node?["id"]?.GetValue<string>() == objectId))
                    return Results.BadRequest(new { detail = "对象不在当前场景中，请先导入对应版本。" });
                var binding = await bindings.UpsertAsync(project, target, objectId, request, Actor(context),
                    cancellationToken);
                var summary = scene is null
                    ? null
                    : Summarize(scene.Value.Document, await bindings.ListAsync(project, target, cancellationToken));
                return Results.Ok(new { binding = ToBindingResponse(binding), summary });
            });

        bindingWrite.MapDelete("/{objectId}", async (string code, string objectId, string? sceneId,
                BindingStore bindings, CancellationToken cancellationToken) =>
            await bindings.DeleteAsync(ProjectStore.NormalizeCode(code),
                string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim(), objectId, cancellationToken)
                ? Results.NoContent()
                : Results.NotFound(new { detail = "绑定不存在。" }));

        // 变更集：baseVersion 必须是当前最新版本；幂等键重复提交返回上次结果。
        write.MapPost("/scenes/{version}/changes", async (string code, string version, string? sceneId,
                JsonNode body, HttpContext context, SceneVersionStore store, CancellationToken cancellationToken) =>
            {
                if (body is not JsonObject changeSet)
                    return Results.BadRequest(new { detail = "变更集必须是 JSON 对象。" });
                var project = ProjectStore.NormalizeCode(code);
                var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
                var idempotencyKey = changeSet["idempotencyKey"]?.GetValue<string>() ?? "";
                var changeSetId = changeSet["changeSetId"]?.GetValue<string>() ?? "";
                if (idempotencyKey.Length is < 8 or > 128)
                    return Results.BadRequest(new { detail = "幂等键需为 8–128 个字符。" });

                var existing = await store.FindChangesetAsync(project, target, idempotencyKey, cancellationToken);
                if (existing is not null && !string.IsNullOrWhiteSpace(existing.ResultVersion))
                    return Results.Ok(new
                    {
                        replayed = true,
                        status = existing.Status,
                        resultVersion = existing.ResultVersion,
                        report = existing.ReportJson is null ? null : JsonNode.Parse(existing.ReportJson)
                    });

                var found = await store.GetAsync(project, target, version, cancellationToken);
                if (found is null) return Results.NotFound(new { detail = "基线版本不存在。" });
                if (!await store.IsHeadAsync(project, target, version, cancellationToken))
                    return Results.Conflict(new { detail = "基线不是最新版本，请拉取最新草稿后重新提交变更。" });

                var document = (JsonObject)JsonNode.Parse(found.Value.DocJson)!;
                var outcome = ChangeSetApplier.Apply(document, changeSet, project);
                if (!outcome.Ok)
                {
                    var rejected = ValidationJson(ValidationReport.Create("change-set", outcome.Issues, 0));
                    await store.RecordChangesetAsync(project, target, idempotencyKey, changeSetId, version,
                        null, "rejected", rejected.ToJsonString(), Actor(context), cancellationToken);
                    return Results.UnprocessableEntity(new { detail = "变更集未通过校验。", report = rejected });
                }

                var nextVersion = await store.NextVersionAsync(project, target, cancellationToken);
                outcome.Document!["version"] = nextVersion;
                var validated = SceneDocumentValidator.Validate(outcome.Document, project);
                if (validated.Report.Status == "fail")
                {
                    var rejected = ValidationJson(validated.Report);
                    await store.RecordChangesetAsync(project, target, idempotencyKey, changeSetId, version,
                        null, "rejected", rejected.ToJsonString(), Actor(context), cancellationToken);
                    return Results.UnprocessableEntity(new { detail = "变更后的文档未通过校验。", report = rejected });
                }

                var info = await store.ImportAsync(project, target, outcome.Document!.ToJsonString(), nextVersion,
                    version, null, validated.Report.Summary.Objects, Actor(context), cancellationToken);
                var applied = ValidationJson(ValidationReport.Create("change-set", outcome.Issues,
                    validated.Report.Summary.Objects));
                await store.RecordChangesetAsync(project, target, idempotencyKey, changeSetId, version,
                    nextVersion, "applied", applied.ToJsonString(), Actor(context), cancellationToken);
                return Results.Created(
                    $"/api/projects/{project}/modeling/scenes/{nextVersion}?sceneId={target}",
                    new
                    {
                        info = ToSceneResponse(info),
                        applied = outcome.Applied,
                        report = applied,
                        validation = ValidationJson(validated.Report)
                    });
            });

        MapPhotoWorkbenchEndpoints(endpoints);

        // ---------- AI 提案（P5） ----------
        var proposalRead = endpoints.MapGroup("/api/projects/{code}/modeling/ai/proposals")
            .RequireAuthorization(PlatformPolicies.ModelImport);

        proposalRead.MapGet("", async (string code, string? sceneId, string? status, AiProposalStore proposals,
            CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var target = string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();
            return Results.Ok((await proposals.ListAsync(project, target, status, cancellationToken))
                .Select(ToProposalResponse));
        });

        // 生成提案：只产出待审批的变更集，不改任何版本。
        write.MapPost("/ai/proposals", async (string code, AiProposalRequest request, HttpContext context,
                SceneVersionStore store, AiProposalStore proposals, AiProviderFactory aiFactory,
                CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                AiRuntime runtime;
                try { runtime = await aiFactory.ResolveAsync(project, cancellationToken); }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = $"AI 配置无效：{exception.Message}" });
                }
                var provider = runtime.Provider;
                var target = string.IsNullOrWhiteSpace(request.SceneId) ? "default" : request.SceneId.Trim();
                var scene = await ResolveSceneAsync(store, project, target, request.BaseVersion, cancellationToken);
                if (scene is null) return Results.NotFound(new { detail = "尚无场景版本，无法生成提案。" });
                if (!await store.IsHeadAsync(project, target, scene.Value.Version, cancellationToken))
                    return Results.Conflict(new { detail = "当前版本不是最新草稿，请刷新后再生成提案。" });
                var draft = await provider.ProposeAsync(project, target, scene.Value.Version,
                    scene.Value.Document, request.Hint, cancellationToken);
                if ((draft.ChangeSet["changes"] as JsonArray)?.Count is not > 0)
                    return Results.Conflict(new { detail = "没有可自动判定的修正。", rationale = draft.Rationale });
                // 先按同一套规则试算：不合规的提案不进入审批队列。
                var dryRun = ChangeSetApplier.Apply((JsonObject)scene.Value.Document.DeepClone(),
                    draft.ChangeSet, project);
                if (!dryRun.Ok)
                    return Results.UnprocessableEntity(new
                    {
                        detail = "AI 提案未通过字段/范围校验，已丢弃。",
                        issues = ValidationJson(ValidationReport.Create("change-set", dryRun.Issues, 0))
                    });
                var record = await proposals.CreateAsync(project, target, scene.Value.Version, draft,
                    Actor(context), cancellationToken);
                return Results.Created($"/api/projects/{project}/modeling/ai/proposals/{record.Id}",
                    new { proposal = ToProposalResponse(record), applied = dryRun.Applied });
            });

        // 照片 Vision 提案（P5 扩展）：图片内联发送，输出仍是可审批的场景变更集。
        // 不发文件路径、不用公网 URL；上游模型可以换，但校验与审批门禁不变。
        write.MapPost("/ai/vision-proposals", async (string code, AiVisionProposalRequest request,
                HttpContext context, SceneVersionStore store, AiProposalStore proposals,
                AiProviderFactory aiFactory, ModelAssetStore assets,
                PhotoCalibrationStore calibrations, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                AiRuntime runtime;
                try { runtime = await aiFactory.ResolveAsync(project, cancellationToken); }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = $"AI 配置无效：{exception.Message}" });
                }
                var provider = runtime.Provider;
                var ai = runtime.Options;
                if (!provider.SupportsVision || !ai.SupportsVision)
                    return Results.Conflict(new { detail = "当前模型不支持图片输入；请配置支持视觉的模型或改用文本提案。" });
                if (string.IsNullOrWhiteSpace(request.PhotoAssetId))
                    return Results.BadRequest(new { detail = "请选择一张现场照片。" });
                var asset = await assets.GetAsync(project, request.PhotoAssetId, cancellationToken);
                if (asset is null || asset.Kind != "photo")
                    return Results.BadRequest(new { detail = "照片资产不存在或不属于该项目。" });
                var path = assets.ResolvePath(asset);
                if (path is null) return Results.NotFound(new { detail = "照片文件缺失，请重新上传。" });

                var target = string.IsNullOrWhiteSpace(request.SceneId) ? "default" : request.SceneId.Trim();
                var scene = await ResolveSceneAsync(store, project, target, request.BaseVersion, cancellationToken);
                if (scene is null) return Results.NotFound(new { detail = "尚无场景版本，无法生成照片提案。" });
                if (!await store.IsHeadAsync(project, target, scene.Value.Version, cancellationToken))
                    return Results.Conflict(new { detail = "当前版本不是最新草稿，请刷新后再生成提案。" });

                var evidence = new JsonObject
                {
                    ["photoAssetId"] = asset.Id,
                    ["displayName"] = asset.DisplayName,
                    ["calibrationId"] = request.CalibrationId
                };
                if (!string.IsNullOrWhiteSpace(request.CalibrationId))
                {
                    var calibration = await calibrations.GetAsync(project, request.CalibrationId, cancellationToken);
                    if (calibration is null) return Results.BadRequest(new { detail = "标定记录不存在。" });
                    // 结构化误差随请求发给模型，避免它只凭"看起来像"就改几何。
                    evidence["calibrationStatus"] = calibration.Status;
                    evidence["evidenceLevel"] = calibration.EvidenceLevel;
                    evidence["medianPx"] = calibration.MedianPx;
                    evidence["p95Px"] = calibration.P95Px;
                    evidence["sampleCount"] = calibration.SampleCount;
                }

                try
                {
                    var photo = new AiPhotoInput(PhotoDataUrl(path, ai.MaxImageBytes), evidence);
                    var draft = await provider.ProposePhotoAsync(project, target, scene.Value.Version,
                        scene.Value.Document, request.Hint, photo, cancellationToken);
                    var dryRun = ChangeSetApplier.Apply((JsonObject)scene.Value.Document.DeepClone(),
                        draft.ChangeSet, project);
                    if (!dryRun.Ok || (draft.ChangeSet["changes"] as JsonArray)?.Count is not > 0)
                        return Results.UnprocessableEntity(new
                        {
                            detail = "AI 照片提案未通过字段/范围校验，或没有可确认的修正，已丢弃。",
                            report = ValidationJson(ValidationReport.Create("ai-photo", dryRun.Issues, 0))
                        });
                    var record = await proposals.CreateAsync(project, target, scene.Value.Version, draft,
                        Actor(context), cancellationToken);
                    return Results.Created($"/api/projects/{project}/modeling/ai/proposals/{record.Id}",
                        new { proposal = ToProposalResponse(record), applied = dryRun.Applied });
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            });

        // 批准：走与人工变更集完全相同的"应用→校验→新版本"路径。
        write.MapPost("/ai/proposals/{id}/approve", async (string code, string id, string? sceneId,
                HttpContext context, SceneVersionStore store, AiProposalStore proposals,
                CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var proposal = await proposals.GetAsync(project, id, cancellationToken);
                if (proposal is null) return Results.NotFound(new { detail = "提案不存在。" });
                if (proposal.Status != "pending") return Results.Conflict(new { detail = $"提案已是 {proposal.Status} 状态。" });
                var target = string.IsNullOrWhiteSpace(sceneId) ? proposal.SceneId : sceneId.Trim();
                if (!await store.IsHeadAsync(project, target, proposal.BaseVersion, cancellationToken))
                {
                    await proposals.DecideAsync(project, id, "rejected", Actor(context), null,
                        "{\"code\":\"STALE_BASE\",\"detail\":\"基线已过期\"}", cancellationToken);
                    return Results.Conflict(new { detail = "基线已过期，提案作废；请基于最新版本重新生成。" });
                }
                var found = await store.GetAsync(project, target, proposal.BaseVersion, cancellationToken);
                if (found is null) return Results.NotFound(new { detail = "基线版本不存在。" });
                var document = (JsonObject)JsonNode.Parse(found.Value.DocJson)!;
                var changeSet = JsonNode.Parse(proposal.ChangeSetJson) as JsonObject
                    ?? throw new ArgumentException("提案变更集损坏。");
                var outcome = ChangeSetApplier.Apply(document, changeSet, project);
                if (!outcome.Ok)
                {
                    await proposals.DecideAsync(project, id, "rejected", Actor(context), null,
                        ValidationJson(ValidationReport.Create("change-set", outcome.Issues, 0)).ToJsonString(),
                        cancellationToken);
                    return Results.UnprocessableEntity(new
                    {
                        detail = "提案在应用时未通过校验，已标记拒绝。",
                        report = ValidationJson(ValidationReport.Create("change-set", outcome.Issues, 0))
                    });
                }
                var nextVersion = await store.NextVersionAsync(project, target, cancellationToken);
                outcome.Document!["version"] = nextVersion;
                var validated = SceneDocumentValidator.Validate(outcome.Document, project);
                if (validated.Report.Status == "fail")
                {
                    await proposals.DecideAsync(project, id, "rejected", Actor(context), null,
                        ValidationJson(validated.Report).ToJsonString(), cancellationToken);
                    return Results.UnprocessableEntity(new { detail = "变更后的文档未通过校验。", report = ValidationJson(validated.Report) });
                }
                var info = await store.ImportAsync(project, target, outcome.Document!.ToJsonString(), nextVersion,
                    proposal.BaseVersion, null, validated.Report.Summary.Objects, Actor(context), cancellationToken);
                await proposals.DecideAsync(project, id, "approved", Actor(context), nextVersion, null, cancellationToken);
                return Results.Created($"/api/projects/{project}/modeling/scenes/{nextVersion}?sceneId={target}",
                    new { info = ToSceneResponse(info), proposal = ToProposalResponse((await proposals.GetAsync(project, id, cancellationToken))!) });
            });

        write.MapPost("/ai/proposals/{id}/reject", async (string code, string id, HttpContext context,
                AiProposalStore proposals, CancellationToken cancellationToken) =>
            await proposals.DecideAsync(ProjectStore.NormalizeCode(code), id, "rejected", Actor(context), null, null,
                cancellationToken)
                ? Results.Ok(new { status = "rejected" })
                : Results.NotFound(new { detail = "提案不存在或已处理。" }));

        // ---------- 前端 JS 补丁：生成 → 人工审批 → 项目级覆盖 ----------
        write.MapPost("/ai/js-patches", async (string code, AiJsPatchRequest request, HttpContext context,
                SceneVersionStore store, AiProposalStore proposals, AiProviderFactory aiFactory,
                ProjectStore projects, TemplateStore templates, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                AiRuntime runtime;
                try { runtime = await aiFactory.ResolveAsync(project, cancellationToken); }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = $"AI 配置无效：{exception.Message}" });
                }
                var provider = runtime.Provider;
                if (!provider.SupportsJsPatch)
                    return Results.Conflict(new { detail = "离线启发式不能生成 JS 补丁，请先配置模型服务。" });
                var record = await projects.GetAsync(project, cancellationToken);
                if (record is null) return Results.NotFound(new { detail = "项目不存在。" });
                var target = string.IsNullOrWhiteSpace(request.SceneId) ? "default" : request.SceneId.Trim();
                var file = string.IsNullOrWhiteSpace(request.TargetFile) ? "layout.js" : request.TargetFile.Trim();
                if (!JsPatchValidator.AllowedFiles.Contains(file, StringComparer.OrdinalIgnoreCase))
                    return Results.BadRequest(new { detail = "目标文件只能是 layout.js / mapping.js。" });
                var path = templates.ResolveSceneAssetPath(project, record.Template, file);
                if (path is null) return Results.NotFound(new { detail = "找不到场景脚本基线文件。" });
                var current = await File.ReadAllTextAsync(path, cancellationToken);
                var scene = await ResolveSceneAsync(store, project, target, request.BaseVersion, cancellationToken);
                var document = scene?.Document ?? new JsonObject { ["objects"] = new JsonArray() };
                try
                {
                    var draft = await provider.ProposeJsPatchAsync(project, target, file, current, document,
                        request.Hint, cancellationToken);
                    // dry-run：只校验补丁，不落盘。审批端点会再校验一次，防止期间文件被改动。
                    JsPatchValidator.Validate(draft.ChangeSet, current);
                    var created = await proposals.CreateAsync(project, target, scene?.Version ?? "js-patch",
                        draft, Actor(context), cancellationToken);
                    return Results.Created($"/api/projects/{project}/modeling/ai/proposals/{created.Id}",
                        new { proposal = ToProposalResponse(created) });
                }
                catch (ArgumentException exception)
                {
                    return Results.BadRequest(new { detail = exception.Message });
                }
            });

        // 落盘比生成更严：manage:projects + Workbench，且必须重新校验基线哈希。
        var patchApproval = endpoints.MapGroup("/api/projects/{code}/modeling/ai/js-patches")
            .RequireAuthorization(PlatformPolicies.ManageProjects).RequireWorkbench();

        patchApproval.MapPost("/{id}/approve", async (string code, string id, HttpContext context,
                AiProposalStore proposals, ProjectStore projects, TemplateStore templates,
                JsPatchStore patchStore, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var proposal = await proposals.GetAsync(project, id, cancellationToken);
                if (proposal is null) return Results.NotFound(new { detail = "提案不存在。" });
                if (proposal.Status != "pending")
                    return Results.Conflict(new { detail = $"提案已是 {proposal.Status} 状态。" });
                var patch = JsonNode.Parse(proposal.ChangeSetJson) as JsonObject;
                if (patch?["proposalType"]?.GetValue<string>() != "js-patch")
                    return Results.BadRequest(new { detail = "该提案不是 JS 补丁。" });
                var file = patch["targetFile"]?.GetValue<string>() ?? "";
                var record = await projects.GetAsync(project, cancellationToken);
                if (record is null) return Results.NotFound(new { detail = "项目不存在。" });
                var path = templates.ResolveSceneAssetPath(project, record.Template, file);
                if (path is null) return Results.NotFound(new { detail = "找不到场景脚本基线文件。" });
                var current = await File.ReadAllTextAsync(path, cancellationToken);
                try
                {
                    var validated = JsPatchValidator.Validate(patch, current);
                    var applied = await patchStore.ApplyAsync(project, file, current, validated.Content,
                        cancellationToken);
                    await proposals.DecideAsync(project, id, "approved", Actor(context), $"js:{file}", null,
                        cancellationToken);
                    return Results.Ok(new
                    {
                        applied = true,
                        targetFile = file,
                        url = applied.Url,
                        sha256 = applied.Sha256,
                        backup = applied.BackupPath is null ? null : Path.GetFileName(applied.BackupPath),
                        detail = "已写入项目级覆盖；场景资源解析结果变化后页面会整页重载。"
                    });
                }
                catch (ArgumentException exception)
                {
                    return Results.Conflict(new { detail = exception.Message });
                }
            });

        // ---------- Worker(服务身份,令牌鉴权) ----------
        var worker = endpoints.MapGroup("/api/modeling/worker");

        // 长任务心跳:刷新租约,避免 Worker 正常处理中被别的 Worker 抢走(所以用服务令牌,不占用户会话)。
        worker.MapPost("/jobs/{id}/heartbeat", async (string id, HttpContext context,
            ModelingOptions options, ModelJobStore jobs, CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            return await jobs.HeartbeatAsync(id, cancellationToken) ? Results.NoContent() : Results.NotFound();
        });

        worker.MapPost("/claim", async (ModelJobClaimRequest request, HttpContext context,
            ModelingOptions options, ModelJobStore jobs, ModelAssetStore assets,
            CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            var job = await jobs.ClaimAsync(request.Worker ?? "worker", cancellationToken);
            if (job is null) return Results.NoContent();
            var asset = job.AssetId is null ? null : await assets.GetAsync(job.ProjectCode, job.AssetId, cancellationToken);
            return Results.Ok(new
            {
                job.Id, job.ProjectCode, job.Kind, job.Status, job.Attempt, job.CancelRequested,
                job.InputJson,
                asset = asset is null ? null : ToAssetResponse(asset),
                assetUrl = asset is null ? null
                    : $"/api/modeling/worker/assets/{asset.Id}?project={job.ProjectCode}"
            });
        });

        worker.MapGet("/assets/{id}", async (string id, string? project, HttpContext context,
            ModelingOptions options, ModelAssetStore assets, CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(project)) return Results.BadRequest(new { detail = "缺少项目标识。" });
            var asset = await assets.GetAsync(ProjectStore.NormalizeCode(project), id, cancellationToken);
            if (asset is null) return Results.NotFound(new { detail = "资产不存在。" });
            var path = assets.ResolvePath(asset);
            if (path is null) return Results.NotFound(new { detail = "资产文件缺失。" });
            return Results.File(path, "application/octet-stream");
        });

        // 结果回传:作业产出若有场景文档,先用同一份校验器验;不合格一律记 failed 并回报告,
        // 不允许"部分成功"混进草稿。
        worker.MapPost("/jobs/{id}/result", async (string id, ModelJobResultRequest request, HttpContext context,
            ModelingOptions options, ModelJobStore jobs, CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            var job = await jobs.GetByIdAsync(id, cancellationToken);
            if (job is null) return Results.NotFound(new { detail = "作业不存在。" });

            var status = string.IsNullOrWhiteSpace(request.Status) ? ModelJobStatus.Succeeded : request.Status!;
            JsonNode? output = request.Output;
            JsonNode? error = request.Error;
            JsonObject? validation = null;

            if (status == ModelJobStatus.Succeeded && output?["sceneDocument"] is JsonNode scene)
            {
                var validated = SceneDocumentValidator.Validate(scene, job.ProjectCode);
                validation = ValidationJson(validated.Report);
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

            var completion = await jobs.CompleteAsync(id, request.Worker ?? "worker", status,
                request.Progress ?? (status == ModelJobStatus.Succeeded ? 100 : 0), request.Stage,
                output?.ToJsonString(), error?.ToJsonString(), cancellationToken);
            if (!completion.Accepted)
                return Results.Conflict(new { detail = completion.Reason, job = ToJobResponse(
                    (await jobs.GetByIdAsync(id, cancellationToken))!) });

            var updated = await jobs.GetByIdAsync(id, cancellationToken);
            return Results.Ok(new
            {
                job = ToJobResponse(updated!),
                completion.Discarded,
                completion.Reason,
                validation
            });
        });

        return endpoints;
    }

    private static bool WorkerAllowed(HttpContext context, ModelingOptions options)
    {
        if (!options.HasWorker) return false;
        var provided = context.Request.Headers["X-Model-Worker-Token"].ToString();
        if (string.IsNullOrEmpty(provided)) return false;
        var left = Encoding.UTF8.GetBytes(provided);
        var right = Encoding.UTF8.GetBytes(options.WorkerToken);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static JsonObject ValidationJson(ValidationReport report) => new()
    {
        ["schemaVersion"] = report.SchemaVersion,
        ["target"] = report.Target,
        ["status"] = report.Status,
        ["checkedAt"] = report.CheckedAt.ToString("O"),
        ["issues"] = new JsonArray(report.Issues.Select(issue => (JsonNode)new JsonObject
        {
            ["severity"] = issue.Severity,
            ["code"] = issue.Code,
            ["path"] = issue.Path,
            ["message"] = issue.Message,
            ["objectId"] = issue.ObjectId
        }).ToArray()),
        ["summary"] = new JsonObject
        {
            ["errors"] = report.Summary.Errors,
            ["warnings"] = report.Summary.Warnings,
            ["objects"] = report.Summary.Objects
        }
    };

    private static JsonNode? ParseOutput(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }


    private static async Task<(string Version, JsonObject Document)?> ResolveSceneAsync(SceneVersionStore store,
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

    /// <summary>绑定审查：未绑定、冲突、跨层设备是否各有一个网关设备。</summary>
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
            var boundItem = byObject.TryGetValue(id, out var binding);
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

    private static object ToBindingResponse(ObjectBinding binding) => new
    {
        binding.ObjectId, binding.SceneId, binding.BusinessCode, binding.GatewayId, binding.Protocol,
        binding.SourceDrawingNo, binding.CalibrationId, binding.Status, binding.Notes, binding.Revision,
        binding.UpdatedBy, binding.UpdatedAt
    };

    private static object ToCalibrationResponse(PhotoCalibrationRecord record) => new
    {
        record.Id, record.SceneId, record.SceneVersion, record.PhotoAssetId, record.Status,
        record.EvidenceLevel, record.MedianPx, record.P95Px, record.WorldMedianMm, record.SampleCount,
        record.CreatedBy, record.CreatedAt,
        calibration = JsonNode.Parse(record.CalibrationJson)
    };

    private static object ToProposalResponse(AiProposalRecord record)
    {
        var document = JsonNode.Parse(record.ChangeSetJson) as JsonObject;
        var type = document?["proposalType"]?.GetValue<string>() ?? "scene";
        return new
        {
            record.Id, record.SceneId, record.BaseVersion, record.Status, record.Provider, record.Model,
            record.Rationale, record.CreatedBy, record.CreatedAt, record.DecidedBy, record.DecidedAt,
            record.ResultVersion,
            proposalType = type,
            changes = document?["changes"],
            evidence = document?["evidence"],
            // JS 补丁提案把 diff 所需的字段单独下发，前端只做展示，不执行生成的代码。
            patch = type == "js-patch" ? new
            {
                targetFile = document?["targetFile"]?.GetValue<string>(),
                baseSha256 = document?["baseSha256"]?.GetValue<string>(),
                replacements = document?["replacements"]
            } : null
        };
    }

    /// <summary>按文件内容判定图片格式并生成内联 data URL，不依赖扩展名、不暴露内网路径。</summary>
    private static string PhotoDataUrl(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) throw new ArgumentException("照片文件为空或不存在。");
        if (info.Length > maxBytes) throw new ArgumentException($"照片超过 {maxBytes / 1024 / 1024} MB 上限。");
        var bytes = File.ReadAllBytes(path);
        string mime;
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) mime = "image/jpeg";
        else if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            mime = "image/png";
        else if (bytes.Length >= 6 && Encoding.ASCII.GetString(bytes, 0, 6) is "GIF87a" or "GIF89a") mime = "image/gif";
        else if (bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" &&
                 Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") mime = "image/webp";
        else throw new ArgumentException("照片格式只支持 JPEG / PNG / GIF / WebP（按文件内容判定）。");
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    private static object ToSceneResponse(SceneVersionInfo info) => new
    {
        info.SceneId, info.Version, info.Status, info.ParentVersion, info.ObjectCount, info.DocHash,
        info.SourceJobId, info.CreatedBy, info.CreatedAt, info.PublishedAt
    };

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex SceneIdPattern();

    private static object ToAssetResponse(ModelAsset asset) => new
    {
        asset.Id, asset.Kind, asset.DisplayName, asset.SizeBytes, asset.Sha256, asset.ContentType,
        asset.UploadedBy, asset.CreatedAt,
        contentUrl = $"/api/projects/{asset.ProjectCode}/modeling/assets/{asset.Id}/content"
    };

    private static object ToJobResponse(ModelJob job) => new
    {
        job.Id, job.ProjectCode, job.AssetId, job.Kind, job.Status, job.Attempt, job.Progress, job.Stage,
        job.CancelRequested, job.LeaseUntil, job.Worker, job.CreatedBy, job.CreatedAt, job.UpdatedAt,
        hasOutput = job.OutputJson is not null,
        error = job.ErrorJson,
        sceneUrl = job.OutputJson is null ? null
            : $"/api/projects/{job.ProjectCode}/modeling/jobs/{job.Id}/scene"
    };

    private static string Actor(HttpContext context) => context.User.Identity?.Name ?? "system";
}

public sealed record ModelJobRequest(string? AssetId, string? Kind, JsonNode? Input);

public sealed record SceneImportRequest(string? JobId, JsonNode? SceneDocument, string? SceneId, string? Version,
    string? ParentVersion);

public sealed record AiJsPatchRequest(string? SceneId, string? BaseVersion, string? TargetFile, string? Hint);

public sealed record PhotoCalibrationRequest(string JobId, string? SceneId, string? SceneVersion);

public sealed record AiProposalRequest(string? SceneId, string? BaseVersion, string? Hint);

public sealed record AiVisionProposalRequest(string? SceneId, string? BaseVersion,
    string? PhotoAssetId, string? CalibrationId, string? Hint);

public sealed record ModelJobClaimRequest(string? Worker);

public sealed record ModelJobResultRequest(string? Worker, string? Status, int? Progress, string? Stage,
    JsonNode? Output, JsonNode? Error);
