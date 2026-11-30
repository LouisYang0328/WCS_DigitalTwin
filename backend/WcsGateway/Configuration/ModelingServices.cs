using WcsGateway.Modeling;
using WcsGateway.Data;

namespace WcsGateway.Configuration;

/// <summary>
/// 建模子系统装配:资产库按项目落在与 PLC/集成配置同一数据根下
/// (data/projects/{code}/modeling/),数据库只存元数据与作业状态。
/// </summary>
public static class ModelingServices
{
    public static IServiceCollection AddModeling(this IServiceCollection services, IConfiguration configuration,
        string webRoot)
    {
        var options = configuration.GetSection("Modeling").Get<ModelingOptions>() ?? new ModelingOptions();
        options.Validate();
        var gateway = configuration.GetSection("Gateway").Get<GatewayOptions>() ?? new GatewayOptions();
        var connectionFile = GatewayServices.ResolvePath(gateway.ConfigFile, webRoot);
        var dataRoot = Path.GetDirectoryName(connectionFile)
            ?? throw new InvalidOperationException("连接配置目录无效。");
        var projectsRoot = Path.Combine(dataRoot, "projects");

        services.AddSingleton(options);
        services.AddSingleton(provider => new ModelAssetStore(
            provider.GetRequiredService<PlatformDatabase>(), options, projectsRoot));
        services.AddSingleton<ModelJobStore>();
        services.AddSingleton<ModelJobService>();
        services.AddSingleton<SceneWorkflowService>();
        services.AddSingleton<AiModelingService>();
        services.AddSingleton<SceneVersionStore>();
        services.AddSingleton<IPlatformSeedStep, DefaultSceneSeedStep>();
        services.AddSingleton<BindingStore>();
        services.AddSingleton<PhotoCalibrationStore>();
        services.AddSingleton<ProjectPhotoConfigStore>();
        services.AddSingleton<PhotoEvidenceStore>();
        services.AddSingleton<AiProposalStore>();
        services.AddSingleton(new JsPatchStore(webRoot, projectsRoot));

        // AI 提案(P5)：供应商中立，OpenAI 兼容协议。全局配置是默认基线，
        // 每个项目可在前端覆盖 网址 / 模型 / Key（AiProjectConfigStore），
        // AiProviderFactory 按项目合并且动态构造 provider；两者都不回显密钥。
        var ai = configuration.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
        ai.Validate();
        services.AddSingleton(ai);
        services.AddSingleton(new AiProjectConfigStore(projectsRoot, ai));
        // HTTP 客户端超时取允许上限，实际超时由 AiChatClient 按项目配置的 TimeoutSeconds 控制。
        services.AddHttpClient("ai", client => client.Timeout = TimeSpan.FromSeconds(180));
        services.AddSingleton<AiChatClient>();
        // 保留全局单例作为兼容默认；业务端点统一走 AiProviderFactory 按项目解析。
        services.AddSingleton<IAiProposalProvider>(provider => ai.IsLive
            ? new OpenAiCompatibleProposalProvider(ai, provider.GetRequiredService<AiChatClient>())
            : new HeuristicProposalProvider(ai));
        services.AddSingleton<AiProviderFactory>();
        // 项目问答对话日志：txt 按天分文件，目录可在前端改为网关本机任意可写文件夹。
        services.AddSingleton<AiAskLogStore>();
        services.AddSingleton<AiAskService>();
        return services;
    }
}
