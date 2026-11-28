using System.Collections.Concurrent;
using WcsGateway.Data;
using WcsGateway.S7.Profiles;

namespace WcsGateway.Configuration;

/// <summary>
/// 按项目解析连接配置存储:每个项目一份 data/projects/{code}/connections.json,
/// 沿用版本化 JSON + 原子写约定。旧的全局 connections.json 在首次访问 default
/// 项目时复制迁移(原文件保留,可人工回滚)。项目发现按目录约定,不依赖数据库,
/// 数据库不可用时网关仍能带起全部现场连接。
/// </summary>
public sealed class ProjectConnectionStores
{
    private readonly ConcurrentDictionary<string, ConnectionConfigStore> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _projectsRoot;
    private readonly string _legacyFile;
    private readonly S7ProfileRegistry _profiles;

    public ProjectConnectionStores(GatewayOptions options, string webRoot, S7ProfileRegistry profiles)
    {
        _profiles = profiles;
        _legacyFile = GatewayServices.ResolvePath(options.ConfigFile, webRoot);
        var dataDirectory = Path.GetDirectoryName(_legacyFile)
            ?? throw new InvalidOperationException("连接配置目录无效。");
        _projectsRoot = Path.Combine(dataDirectory, "projects");
    }

    public ConnectionConfigStore For(string project) =>
        _stores.GetOrAdd(ProjectStore.NormalizeCode(project), CreateStore);

    public IReadOnlyList<string> KnownProjects()
    {
        var known = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { ProjectStore.DefaultCode };
        if (Directory.Exists(_projectsRoot))
        {
            foreach (var directory in Directory.GetDirectories(_projectsRoot))
            {
                if (!File.Exists(Path.Combine(directory, "connections.json"))) continue;
                try { known.Add(ProjectStore.NormalizeCode(Path.GetFileName(directory))); }
                catch (ArgumentException) { /* 非法目录名跳过,不影响其他项目 */ }
            }
        }
        return known.ToArray();
    }

    private ConnectionConfigStore CreateStore(string code)
    {
        var path = Path.Combine(_projectsRoot, code, "connections.json");
        if (code == ProjectStore.DefaultCode && !File.Exists(path) && File.Exists(_legacyFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(_legacyFile, path);
        }
        return new ConnectionConfigStore(path, _profiles);
    }
}
