using System.Text;
using System.Text.Json.Nodes;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

internal enum AiModelingStatus
{
    Success,
    Invalid,
    Missing,
    Conflict,
    Rejected
}

internal sealed record AiProposalGeneration(AiModelingStatus Status, string? Detail = null,
    AiProposalRecord? Proposal = null, int? Applied = null, ValidationReport? Report = null, string? Rationale = null);

internal sealed record JsPatchApproval(AiModelingStatus Status, string Detail,
    string? TargetFile = null, JsPatchApplyResult? Patch = null);

internal sealed class AiModelingService(SceneVersionStore scenes, AiProposalStore proposals,
    AiProviderFactory aiFactory, ModelAssetStore assets, PhotoCalibrationStore calibrations,
    ProjectStore projects, TemplateStore templates, JsPatchStore patchStore)
{
    private const string StaleScene = "当前版本不是最新草稿，请刷新后再生成提案。";

    public async Task<AiProposalGeneration> GenerateSceneProposalAsync(string project, string? sceneId,
        string? baseVersion, string? hint, string actor, CancellationToken cancellationToken)
    {
        var (runtime, failure) = await ResolveRuntimeAsync(project, cancellationToken);
        if (runtime is null) return failure!;
        var target = NormalizeSceneId(sceneId);
        var scene = await SceneWorkflowService.ResolveSceneAsync(scenes, project, target, baseVersion, cancellationToken);
        if (scene is null)
            return new(AiModelingStatus.Missing, "尚无场景版本，无法生成提案。");
        if (!await scenes.IsHeadAsync(project, target, scene.Value.Version, cancellationToken))
            return new(AiModelingStatus.Conflict, StaleScene);

        var draft = await runtime.Provider.ProposeAsync(project, target, scene.Value.Version,
            scene.Value.Document, hint, cancellationToken);
        if ((draft.ChangeSet["changes"] as JsonArray)?.Count is not > 0)
            return new(AiModelingStatus.Conflict, "没有可自动判定的修正。", Rationale: draft.Rationale);
        // 先试算，不合规的提案不进入审批队列。
        var dryRun = ChangeSetApplier.Apply((JsonObject)scene.Value.Document.DeepClone(), draft.ChangeSet, project);
        if (!dryRun.Ok)
            return new(AiModelingStatus.Rejected, "AI 提案未通过字段/范围校验，已丢弃。",
                Report: ValidationReport.Create("change-set", dryRun.Issues, 0));

        var record = await proposals.CreateAsync(project, target, scene.Value.Version, draft, actor, cancellationToken);
        return new(AiModelingStatus.Success, Proposal: record, Applied: dryRun.Applied);
    }

    public async Task<AiProposalGeneration> GeneratePhotoProposalAsync(string project, string? sceneId,
        string? baseVersion, string? photoAssetId, string? calibrationId, string? hint, string actor,
        CancellationToken cancellationToken)
    {
        var (runtime, failure) = await ResolveRuntimeAsync(project, cancellationToken);
        if (runtime is null) return failure!;
        var provider = runtime.Provider;
        var ai = runtime.Options;
        if (!provider.SupportsVision || !ai.SupportsVision)
            return new(AiModelingStatus.Conflict, "当前模型不支持图片输入；请配置支持视觉的模型或改用文本提案。");
        if (string.IsNullOrWhiteSpace(photoAssetId))
            return new(AiModelingStatus.Invalid, "请选择一张现场照片。");
        var asset = await assets.GetAsync(project, photoAssetId, cancellationToken);
        if (asset is null || asset.Kind != "photo")
            return new(AiModelingStatus.Invalid, "照片资产不存在或不属于该项目。");
        var path = assets.ResolvePath(asset);
        if (path is null) return new(AiModelingStatus.Missing, "照片文件缺失，请重新上传。");

        var target = NormalizeSceneId(sceneId);
        var scene = await SceneWorkflowService.ResolveSceneAsync(scenes, project, target, baseVersion, cancellationToken);
        if (scene is null)
            return new(AiModelingStatus.Missing, "尚无场景版本，无法生成照片提案。");
        if (!await scenes.IsHeadAsync(project, target, scene.Value.Version, cancellationToken))
            return new(AiModelingStatus.Conflict, StaleScene);

        var evidence = new JsonObject
        {
            ["photoAssetId"] = asset.Id,
            ["displayName"] = asset.DisplayName,
            ["calibrationId"] = calibrationId
        };
        if (!string.IsNullOrWhiteSpace(calibrationId))
        {
            var calibration = await calibrations.GetAsync(project, calibrationId, cancellationToken);
            if (calibration is null) return new(AiModelingStatus.Invalid, "标定记录不存在。");
            // 将结构化误差随请求发给模型，减少仅凭视觉推测的修正。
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
                scene.Value.Document, hint, photo, cancellationToken);
            var dryRun = ChangeSetApplier.Apply((JsonObject)scene.Value.Document.DeepClone(), draft.ChangeSet, project);
            if (!dryRun.Ok || (draft.ChangeSet["changes"] as JsonArray)?.Count is not > 0)
                return new(AiModelingStatus.Rejected, "AI 照片提案未通过字段/范围校验，或没有可确认的修正，已丢弃。",
                    Report: ValidationReport.Create("ai-photo", dryRun.Issues, 0));

            var record = await proposals.CreateAsync(project, target, scene.Value.Version, draft, actor, cancellationToken);
            return new(AiModelingStatus.Success, Proposal: record, Applied: dryRun.Applied);
        }
        catch (ArgumentException exception)
        {
            return new(AiModelingStatus.Invalid, exception.Message);
        }
    }

    public async Task<AiProposalGeneration> GenerateJsPatchAsync(string project, string? sceneId,
        string? baseVersion, string? targetFile, string? hint, string actor, CancellationToken cancellationToken)
    {
        var (runtime, failure) = await ResolveRuntimeAsync(project, cancellationToken);
        if (runtime is null) return failure!;
        var provider = runtime.Provider;
        if (!provider.SupportsJsPatch)
            return new(AiModelingStatus.Conflict, "离线启发式不能生成 JS 补丁，请先配置模型服务。");
        var record = await projects.GetAsync(project, cancellationToken);
        if (record is null) return new(AiModelingStatus.Missing, "项目不存在。");
        var target = NormalizeSceneId(sceneId);
        var file = string.IsNullOrWhiteSpace(targetFile) ? "layout.js" : targetFile.Trim();
        if (!JsPatchValidator.AllowedFiles.Contains(file, StringComparer.OrdinalIgnoreCase))
            return new(AiModelingStatus.Invalid, "目标文件只能是 layout.js / mapping.js。");
        var path = templates.ResolveSceneAssetPath(project, record.Template, file);
        if (path is null) return new(AiModelingStatus.Missing, "找不到场景脚本基线文件。");
        var current = await File.ReadAllTextAsync(path, cancellationToken);
        var scene = await SceneWorkflowService.ResolveSceneAsync(scenes, project, target, baseVersion, cancellationToken);
        var document = scene?.Document ?? new JsonObject { ["objects"] = new JsonArray() };
        try
        {
            var draft = await provider.ProposeJsPatchAsync(project, target, file, current, document, hint, cancellationToken);
            // 生成期间只校验。审批时再核对当时的基线。
            JsPatchValidator.Validate(draft.ChangeSet, current);
            var created = await proposals.CreateAsync(project, target, scene?.Version ?? "js-patch",
                draft, actor, cancellationToken);
            return new(AiModelingStatus.Success, Proposal: created);
        }
        catch (ArgumentException exception)
        {
            return new(AiModelingStatus.Invalid, exception.Message);
        }
    }

    public async Task<JsPatchApproval> ApproveJsPatchAsync(string project, string id, string actor,
        CancellationToken cancellationToken)
    {
        var proposal = await proposals.GetAsync(project, id, cancellationToken);
        if (proposal is null) return new(AiModelingStatus.Missing, "提案不存在。");
        if (proposal.Status != "pending")
            return new(AiModelingStatus.Conflict, $"提案已是 {proposal.Status} 状态。");
        var patch = JsonNode.Parse(proposal.ChangeSetJson) as JsonObject;
        if (patch?["proposalType"]?.GetValue<string>() != "js-patch")
            return new(AiModelingStatus.Invalid, "该提案不是 JS 补丁。");
        var file = patch["targetFile"]?.GetValue<string>() ?? "";
        var record = await projects.GetAsync(project, cancellationToken);
        if (record is null) return new(AiModelingStatus.Missing, "项目不存在。");
        var path = templates.ResolveSceneAssetPath(project, record.Template, file);
        if (path is null) return new(AiModelingStatus.Missing, "找不到场景脚本基线文件。");
        var current = await File.ReadAllTextAsync(path, cancellationToken);
        try
        {
            var validated = JsPatchValidator.Validate(patch, current);
            var applied = await patchStore.ApplyAsync(project, file, current, validated.Content, cancellationToken);
            await proposals.DecideAsync(project, id, "approved", actor, $"js:{file}", null, cancellationToken);
            return new(AiModelingStatus.Success, "已写入项目级覆盖；场景资源解析结果变化后页面会整页重载。", file, applied);
        }
        catch (ArgumentException exception)
        {
            return new(AiModelingStatus.Conflict, exception.Message);
        }
    }

    private async Task<(AiRuntime? Runtime, AiProposalGeneration? Failure)> ResolveRuntimeAsync(string project,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await aiFactory.ResolveAsync(project, cancellationToken), null);
        }
        catch (ArgumentException exception)
        {
            return (null, new AiProposalGeneration(AiModelingStatus.Invalid, $"AI 配置无效：{exception.Message}"));
        }
    }

    private static string NormalizeSceneId(string? sceneId) => string.IsNullOrWhiteSpace(sceneId) ? "default" : sceneId.Trim();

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
}
