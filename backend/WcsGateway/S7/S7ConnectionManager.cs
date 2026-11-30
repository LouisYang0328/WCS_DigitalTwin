using System.Collections.Concurrent;
using WcsGateway.Configuration;
using WcsGateway.Data;
using WcsGateway.S7.Profiles;
using WcsGateway.S7.Transport;

namespace WcsGateway.S7;

/// <summary>
/// 连接生命周期按项目隔离:每个项目一组会话与一份配置文件,设备标识只在项目内唯一,
/// 端点去重、启停、增删改都限定在项目内,项目之间互不可见。
/// </summary>
public sealed class S7ConnectionManager : IHostedService
{
    private readonly ConcurrentDictionary<string, Lazy<ConcurrentDictionary<string, S7ConnectionSession>>> _projects =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _mutations = new(1, 1);
    private readonly ProjectConnectionStores _stores;
    private readonly S7ProfileRegistry _profiles;
    private readonly IPlcClientFactory _clientFactory;
    private readonly S7PollingOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private volatile bool _booted;

    public S7ConnectionManager(ProjectConnectionStores stores, S7ProfileRegistry profiles,
        IPlcClientFactory clientFactory, S7PollingOptions options, ILoggerFactory loggerFactory)
    {
        _stores = stores;
        _profiles = profiles;
        _clientFactory = clientFactory;
        _options = options;
        _loggerFactory = loggerFactory;
        foreach (var project in stores.KnownProjects()) EnsureProject(project);
    }

    public IReadOnlyList<ConnectionSnapshot> List(string project) => EnsureProject(project).Values
        .Select(session => session.Snapshot(includeBlockData: false))
        .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public ConnectionSnapshot? Get(string project, string id, bool includeRawBytes = true) =>
        EnsureProject(project).TryGetValue(id, out var session)
            ? session.Snapshot(includeRawBytes: includeRawBytes) : null;

    public async Task<ConnectionSnapshot> CreateAsync(string project, ConnectionRequest request)
    {
        var sessions = EnsureProject(project);
        await _mutations.WaitAsync();
        try
        {
            var config = ConnectionRequestValidator.Validate(request, _profiles);
            EnsureEndpointAvailable(sessions, config);
            var session = NewSession(config);
            // 持久化成功后才改变运行状态，避免文件写入失败后遗留未保存的连接。
            _stores.For(project).Save(Configs(sessions).Append(config));
            sessions[config.Id] = session;
            session.Start();
            return session.Snapshot();
        }
        finally { _mutations.Release(); }
    }

    public async Task<ConnectionSnapshot?> UpdateAsync(string project, string id, ConnectionRequest request)
    {
        var sessions = EnsureProject(project);
        await _mutations.WaitAsync();
        try
        {
            if (!sessions.TryGetValue(id, out var previous)) return null;
            var deviceId = previous.Config.Id;
            var config = ConnectionRequestValidator.Validate(request, _profiles, deviceId) with { Enabled = previous.Config.Enabled };
            EnsureEndpointAvailable(sessions, config, deviceId);
            var session = NewSession(config);
            _stores.For(project).Save(Configs(sessions).Where(item => item.Id != deviceId).Append(config));
            await previous.StopAsync();
            sessions[deviceId] = session;
            if (config.Enabled) session.Start();
            return session.Snapshot();
        }
        finally { _mutations.Release(); }
    }

    public async Task<ConnectionSnapshot?> ConnectAsync(string project, string id, bool includeRawBytes = true)
    {
        var sessions = EnsureProject(project);
        await _mutations.WaitAsync();
        try
        {
            if (!sessions.TryGetValue(id, out var session)) return null;
            SaveEnabled(project, sessions, session.Config.Id, true);
            session.Start();
            return session.Snapshot(includeRawBytes: includeRawBytes);
        }
        finally { _mutations.Release(); }
    }

    public async Task<ConnectionSnapshot?> DisconnectAsync(string project, string id, bool includeRawBytes = true)
    {
        var sessions = EnsureProject(project);
        await _mutations.WaitAsync();
        try
        {
            if (!sessions.TryGetValue(id, out var session)) return null;
            SaveEnabled(project, sessions, session.Config.Id, false);
            await session.StopAsync();
            return session.Snapshot(includeRawBytes: includeRawBytes);
        }
        finally { _mutations.Release(); }
    }

    public async Task<bool> RemoveAsync(string project, string id)
    {
        var sessions = EnsureProject(project);
        await _mutations.WaitAsync();
        try
        {
            if (!sessions.TryGetValue(id, out var session)) return false;
            var deviceId = session.Config.Id;
            _stores.For(project).Save(Configs(sessions).Where(item => item.Id != deviceId));
            await session.StopAsync();
            sessions.TryRemove(deviceId, out _);
            return true;
        }
        finally { _mutations.Release(); }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _booted = true;
        foreach (var sessions in _projects.Values)
            foreach (var session in sessions.Value.Values.Where(item => item.Config.Enabled)) session.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _mutations.WaitAsync(cancellationToken);
        try
        {
            await Task.WhenAll(_projects.Values.SelectMany(project => project.Value.Values)
                .Select(session => session.StopAsync()));
        }
        finally { _mutations.Release(); }
    }

    // 项目会话惰性装载:启动后新注册的项目在首次访问时加载;已越过启动阶段的项目
    // 立即启动其启用中的连接,保证"启动即连"的语义对懒加载项目同样成立。
    private ConcurrentDictionary<string, S7ConnectionSession> EnsureProject(string project)
    {
        var code = ProjectStore.NormalizeCode(project);
        return _projects.GetOrAdd(code, key => new Lazy<ConcurrentDictionary<string, S7ConnectionSession>>(() =>
        {
            var sessions = new ConcurrentDictionary<string, S7ConnectionSession>(StringComparer.OrdinalIgnoreCase);
            foreach (var config in _stores.For(key).Load())
            {
                var session = NewSession(config);
                sessions[config.Id] = session;
                if (_booted && config.Enabled) session.Start();
            }
            return sessions;
        })).Value;
    }

    private static IEnumerable<ConnectionConfig> Configs(ConcurrentDictionary<string, S7ConnectionSession> sessions) =>
        sessions.Values.Select(session => session.Config);

    private void SaveEnabled(string project, ConcurrentDictionary<string, S7ConnectionSession> sessions,
        string id, bool enabled) =>
        _stores.For(project).Save(Configs(sessions).Select(config =>
            config.Id == id ? config with { Enabled = enabled } : config));

    private S7ConnectionSession NewSession(ConnectionConfig config) => new(config, _profiles,
        _clientFactory, _options, _loggerFactory.CreateLogger<S7ConnectionSession>());

    private static void EnsureEndpointAvailable(ConcurrentDictionary<string, S7ConnectionSession> sessions,
        ConnectionConfig config, string? excludedId = null)
    {
        if (sessions.Values.Any(session => session.Config.Id != excludedId &&
            ConnectionConfigStore.EndpointKey(session.Config) == ConnectionConfigStore.EndpointKey(config)))
            throw new ArgumentException("该设备连接已存在（同协议 + 网络参数 + 站地址）；请编辑原设备并增加读取块，不要重复建立连接。");
    }
}
