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
                ModelJobService service, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var job = await service.SubmitAsync(project, request.AssetId, request.Kind, request.Input,
                    Actor(context), cancellationToken);
                return job is null ? Results.NotFound(new { detail = "项目不存在。" })
                    : Results.Created($"/api/projects/{project}/modeling/jobs/{job.Id}", ToJobResponse(job));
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
                SceneWorkflowService workflow, CancellationToken cancellationToken) =>
            ToSceneImportResponse(await workflow.ImportAsync(code,
                new SceneImportCommand(request.JobId, request.SceneDocument, request.SceneId, request.Version,
                    request.ParentVersion), Actor(context), cancellationToken)));

        // 从项目关联模板的等价 scene.json 导入一版初始草稿（无需另跑 DXF 解析即可绑定/提问/提案）。
        write.MapPost("/scenes/import-template", async (string code, string? sceneId, HttpContext context,
                SceneWorkflowService workflow, CancellationToken cancellationToken) =>
            ToSceneImportResponse(await workflow.ImportTemplateAsync(code, sceneId, Actor(context), cancellationToken)));

        // 发布门禁：冲突与跨层未绑定一律阻断；未绑定的静态对象需显式 allowUnbound 才能发布。
        write.MapPost("/scenes/{version}/publish", async (string code, string version, string? sceneId,
                string? expectPublished, bool? allowUnbound, HttpContext context,
                SceneWorkflowService workflow, CancellationToken cancellationToken) =>
            {
                var outcome = await workflow.PublishAsync(code, version, sceneId, expectPublished, allowUnbound,
                    Actor(context), cancellationToken);
                return outcome.Status switch
                {
                    ScenePublishStatus.Published => Results.Ok(new
                    {
                        info = ToSceneResponse(outcome.Info!), summary = outcome.Summary
                    }),
                    ScenePublishStatus.UnexpectedVersion => Results.Conflict(new
                    {
                        detail = outcome.Detail, expected = expectPublished, published = outcome.CurrentVersion
                    }),
                    ScenePublishStatus.UnreadyBindings => Results.Conflict(new
                    {
                        detail = outcome.Detail, summary = outcome.Summary
                    }),
                    ScenePublishStatus.MissingVersion => Results.NotFound(new { detail = outcome.Detail }),
                    _ => throw new InvalidOperationException("未知的场景发布结果。")
                };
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
                SceneWorkflowService workflow, CancellationToken cancellationToken) =>
            await workflow.SummarizeBindingsAsync(code, sceneId, version, cancellationToken) is { } outcome
                ? Results.Ok(new { version = outcome.Version, summary = outcome.Summary })
                : Results.NotFound(new { detail = "尚无场景版本。" }));

        var bindingWrite = endpoints.MapGroup("/api/projects/{code}/modeling/bindings")
            .RequireAuthorization(PlatformPolicies.ModelEdit).RequireWorkbench();

        bindingWrite.MapPut("/{objectId}", async (string code, string objectId, string? sceneId,
                BindingRequest request, HttpContext context, SceneWorkflowService workflow,
                CancellationToken cancellationToken) =>
            await workflow.SaveBindingAsync(code, objectId, sceneId, request, Actor(context), cancellationToken) is { } outcome
                ? Results.Ok(new { binding = ToBindingResponse(outcome.Binding), summary = outcome.Summary })
                : Results.BadRequest(new { detail = "对象不在当前场景中，请先导入对应版本。" }));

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
                if (changeSetId.Length > 64)
                    return Results.BadRequest(new { detail = "变更集标识不能超过 64 个字符。" });

                var result = await store.CommitManualChangeAsync(project, target, version, changeSet, idempotencyKey,
                    changeSetId, Actor(context), cancellationToken);
                return result.Status switch
                {
                    SceneMutationStatus.Replayed => Results.Ok(new
                    {
                        replayed = true, status = "applied", result.ResultVersion, report = result.Report
                    }),
                    SceneMutationStatus.Missing => Results.NotFound(new { detail = result.Detail }),
                    SceneMutationStatus.Conflict => Results.Conflict(new { detail = result.Detail }),
                    SceneMutationStatus.Rejected => Results.UnprocessableEntity(new
                    {
                        detail = result.Detail, report = result.Report
                    }),
                    SceneMutationStatus.Created => Results.Created($"/api/projects/{project}/modeling/scenes/{result.ResultVersion}?sceneId={target}",
                        new
                        {
                            info = ToSceneResponse(result.Info!),
                            result.Applied,
                            report = result.Report,
                            validation = ValidationJson(result.Validation!)
                        }),
                    _ => throw new InvalidOperationException("场景变更返回了未知状态。")
                };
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
            AiModelingService ai, CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var result = await ai.GenerateSceneProposalAsync(project, request.SceneId, request.BaseVersion,
                request.Hint, Actor(context), cancellationToken);
            return ToAiProposalResult(project, result);
        });

        write.MapPost("/ai/vision-proposals", async (string code, AiVisionProposalRequest request,
            HttpContext context, AiModelingService ai, CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var result = await ai.GeneratePhotoProposalAsync(project, request.SceneId, request.BaseVersion,
                request.PhotoAssetId, request.CalibrationId, request.Hint, Actor(context), cancellationToken);
            return ToAiProposalResult(project, result, photoReport: true);
        });

        // 批准：走与人工变更集完全相同的"应用→校验→新版本"路径。
        write.MapPost("/ai/proposals/{id}/approve", async (string code, string id, string? sceneId,
                HttpContext context, SceneVersionStore store, CancellationToken cancellationToken) =>
            {
                var project = ProjectStore.NormalizeCode(code);
                var result = await store.ApproveSceneProposalAsync(project, id, sceneId, Actor(context), cancellationToken);
                return result.Status switch
                {
                    SceneMutationStatus.Missing => Results.NotFound(new { detail = result.Detail }),
                    SceneMutationStatus.Conflict => Results.Conflict(new { detail = result.Detail }),
                    SceneMutationStatus.Rejected => Results.UnprocessableEntity(new
                    {
                        detail = result.Detail, report = ValidationJson(result.Report!)
                    }),
                    SceneMutationStatus.Created => Results.Created(
                        $"/api/projects/{project}/modeling/scenes/{result.Info!.Version}?sceneId={result.Info.SceneId}",
                        new { info = ToSceneResponse(result.Info), proposal = ToProposalResponse(result.Proposal!) }),
                    _ => throw new InvalidOperationException("提案审批返回了未知状态。")
                };
            });

        write.MapPost("/ai/proposals/{id}/reject", async (string code, string id, HttpContext context,
                AiProposalStore proposals, CancellationToken cancellationToken) =>
            await proposals.DecideAsync(ProjectStore.NormalizeCode(code), id, "rejected", Actor(context), null, null,
                cancellationToken)
                ? Results.Ok(new { status = "rejected" })
                : Results.NotFound(new { detail = "提案不存在或已处理。" }));

        // ---------- 前端 JS 补丁：生成 → 人工审批 → 项目级覆盖 ----------
        write.MapPost("/ai/js-patches", async (string code, AiJsPatchRequest request, HttpContext context,
            AiModelingService ai, CancellationToken cancellationToken) =>
        {
            var project = ProjectStore.NormalizeCode(code);
            var result = await ai.GenerateJsPatchAsync(project, request.SceneId, request.BaseVersion,
                request.TargetFile, request.Hint, Actor(context), cancellationToken);
            return ToAiProposalResult(project, result);
        });

        var patchApproval = endpoints.MapGroup("/api/projects/{code}/modeling/ai/js-patches")
            .RequireAuthorization(PlatformPolicies.ManageProjects).RequireWorkbench();

        patchApproval.MapPost("/{id}/approve", async (string code, string id, HttpContext context,
            AiModelingService ai, CancellationToken cancellationToken) =>
        {
            var result = await ai.ApproveJsPatchAsync(ProjectStore.NormalizeCode(code), id, Actor(context),
                cancellationToken);
            if (result.Status != AiModelingStatus.Success)
                return ToAiFailure(result.Status, result.Detail);

            var patch = result.Patch!;
            return Results.Ok(new
            {
                applied = true,
                targetFile = result.TargetFile,
                url = patch.Url,
                sha256 = patch.Sha256,
                backup = patch.BackupPath is null ? null : Path.GetFileName(patch.BackupPath),
                detail = result.Detail
            });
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
            ModelingOptions options, ModelJobService service, CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            if (await service.ClaimAsync(request.Worker, cancellationToken) is not { } claimed)
                return Results.NoContent();
            var (job, asset) = claimed;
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
            ModelingOptions options, ModelJobService service, CancellationToken cancellationToken) =>
        {
            if (!WorkerAllowed(context, options)) return Results.NotFound();
            var result = await service.CompleteAsync(id, request.Worker, request.Status, request.Progress,
                request.Stage, request.Output, request.Error, cancellationToken);
            if (result is null) return Results.NotFound(new { detail = "作业不存在。" });
            var (job, completion, validation) = result;
            if (!completion.Accepted)
                return Results.Conflict(new { detail = completion.Reason, job = ToJobResponse(job) });
            return Results.Ok(new
            {
                job = ToJobResponse(job),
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

    private static JsonObject ValidationJson(ValidationReport report) => SceneVersionStore.ValidationJson(report);

    private static JsonNode? ParseOutput(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }


    private static IResult ToSceneImportResponse(SceneImportOutcome outcome)
    {
        if (outcome.Status == SceneImportStatus.Imported)
        {
            var info = outcome.Info!;
            return Results.Created($"/api/projects/{info.ProjectCode}/modeling/scenes/{info.Version}?sceneId={info.SceneId}",
                new { info = ToSceneResponse(info), validation = ValidationJson(outcome.Validation!) });
        }
        return outcome.Status switch
        {
            SceneImportStatus.MissingJob or SceneImportStatus.MissingProject or SceneImportStatus.MissingTemplateDocument
                => Results.NotFound(new { detail = outcome.Detail }),
            SceneImportStatus.UnfinishedJob => Results.Conflict(new { detail = outcome.Detail }),
            SceneImportStatus.BlockingQuality => Results.UnprocessableEntity(new
            {
                detail = outcome.Detail, quality = outcome.Quality
            }),
            SceneImportStatus.MissingJobDocument => Results.UnprocessableEntity(new { detail = outcome.Detail }),
            SceneImportStatus.InvalidDocument => Results.UnprocessableEntity(new
            {
                detail = outcome.Detail, validation = ValidationJson(outcome.Validation!)
            }),
            SceneImportStatus.MissingSource or SceneImportStatus.InvalidSceneId
                => Results.BadRequest(new { detail = outcome.Detail }),
            _ => throw new InvalidOperationException("未知的场景导入结果。")
        };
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

    private static IResult ToAiProposalResult(string project, AiProposalGeneration result, bool photoReport = false)
    {
        if (result.Status == AiModelingStatus.Success)
        {
            var record = result.Proposal!;
            var location = $"/api/projects/{project}/modeling/ai/proposals/{record.Id}";
            var proposal = ToProposalResponse(record);
            return result.Applied is int applied
                ? Results.Created(location, new { proposal, applied })
                : Results.Created(location, new { proposal });
        }
        if (result.Status == AiModelingStatus.Rejected)
        {
            var report = ValidationJson(result.Report!);
            return photoReport
                ? Results.UnprocessableEntity(new { detail = result.Detail, report })
                : Results.UnprocessableEntity(new { detail = result.Detail, issues = report });
        }
        if (result.Status == AiModelingStatus.Conflict && result.Rationale is not null)
            return Results.Conflict(new { detail = result.Detail, rationale = result.Rationale });
        return ToAiFailure(result.Status, result.Detail);
    }

    private static IResult ToAiFailure(AiModelingStatus status, string? detail) => status switch
    {
        AiModelingStatus.Invalid => Results.BadRequest(new { detail }),
        AiModelingStatus.Missing => Results.NotFound(new { detail }),
        AiModelingStatus.Conflict => Results.Conflict(new { detail }),
        _ => throw new InvalidOperationException("AI 建模返回了未知状态。")
    };

    private static object ToSceneResponse(SceneVersionInfo info) => new
    {
        info.SceneId, info.Version, info.Status, info.ParentVersion, info.ObjectCount, info.DocHash,
        info.SourceJobId, info.CreatedBy, info.CreatedAt, info.PublishedAt
    };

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
