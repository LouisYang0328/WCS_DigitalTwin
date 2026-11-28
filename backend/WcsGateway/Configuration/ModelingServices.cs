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
        services.AddSingleton<SceneVersionStore>();
        services.AddSingleton<BindingStore>();
        services.AddSingleton<PhotoCalibrationStore>();
        services.AddSingleton<AiProposalStore>();

        // AI 提案(P5)：默认关闭；配置了 Endpoint+ApiKey 才调用外部模型，否则用离线启发式。
        var ai = configuration.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
        ai.Validate();
        services.AddSingleton(ai);
        services.AddHttpClient("ai", client => client.Timeout = TimeSpan.FromSeconds(ai.TimeoutSeconds));
        services.AddSingleton<IAiProposalProvider>(provider => ai.Enabled && ai.HasKey
            ? new DeepSeekProposalProvider(ai, provider.GetRequiredService<ILogger<DeepSeekProposalProvider>>(),
                provider.GetRequiredService<IHttpClientFactory>())
            : new HeuristicProposalProvider(ai));
        return services;
    }
}
