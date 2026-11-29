using System.Collections.Concurrent;
using WcsGateway.Data;

namespace WcsGateway.Configuration;

/// <summary>
/// 按项目解析集成互联配置存储:每个项目一份 data/projects/{code}/integrations.json,
/// 与 PLC 连接配置同目录约定;项目发现按目录,不依赖数据库。
/// </summary>
public sealed class ProjectIntegrationStores
{
    private readonly ConcurrentDictionary<string, IntegrationConfigStore> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _projectsRoot;

    public ProjectIntegrationStores(GatewayOptions options, string webRoot)
    {
        var connectionFile = GatewayServices.ResolvePath(options.ConfigFile, webRoot);
        var dataDirectory = Path.GetDirectoryName(connectionFile)
            ?? throw new InvalidOperationException("连接配置目录无效。");
        _projectsRoot = Path.Combine(dataDirectory, "projects");
    }

    public IntegrationConfigStore For(string project) =>
        _stores.GetOrAdd(ProjectStore.NormalizeCode(project), CreateStore);

    private IntegrationConfigStore CreateStore(string code) =>
        new(Path.Combine(_projectsRoot, code, "integrations.json"));
}
