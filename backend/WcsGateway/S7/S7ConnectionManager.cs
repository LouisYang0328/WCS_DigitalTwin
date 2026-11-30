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
    private readonly ConcurrentDictionary<string, Lazy<ProjectState>> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lifecycle = new();
    private readonly ProjectConnectionStores _stores;
    private readonly S7ProfileRegistry _profiles;
    private readonly IPlcClientFactory _clientFactory;
    private readonly S7PollingOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private volatile bool _running;
    private bool _stopping;
    private int _activeMutations;
    private TaskCompletionSource? _mutationsDrained;
    private Task? _shutdown;

    private sealed class ProjectState(ConnectionConfigStore store)
    {
        public ConnectionConfigStore Store { get; } = store;
        public ConcurrentDictionary<string, S7ConnectionSession> Sessions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SemaphoreSlim Mutations { get; } = new(1, 1);
        public volatile bool Started;
    }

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

    public IReadOnlyList<ConnectionSnapshot> List(string project) => EnsureProject(project).Sessions.Values
        .Select(session => session.Snapshot(includeBlockData: false))
        .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public ConnectionSnapshot? Get(string project, string id, bool includeRawBytes = true) =>
        EnsureProject(project).Sessions.TryGetValue(id, out var session)
            ? session.Snapshot(includeRawBytes: includeRawBytes) : null;

    public Task<ConnectionSnapshot> CreateAsync(string project, ConnectionRequest request) =>
        MutateAsync(project, state =>
        {
            var config = ConnectionRequestValidator.Validate(request, _profiles);
            EnsureEndpointAvailable(state.Sessions, config);
            var session = NewSession(config);
            // 持久化成功后才改变运行状态，避免文件写入失败后遗留未保存的连接。
            state.Store.Save(Configs(state).Append(config));
            state.Sessions[config.Id] = session;
            EnableSession(session);
            return Task.FromResult(session.Snapshot());
        });

    public Task<ConnectionSnapshot?> UpdateAsync(string project, string id, ConnectionRequest request) =>
        MutateAsync<ConnectionSnapshot?>(project, async state =>
        {
            if (!state.Sessions.TryGetValue(id, out var previous)) return null;
            var deviceId = previous.Config.Id;
            var config = ConnectionRequestValidator.Validate(request, _profiles, deviceId) with { Enabled = previous.Config.Enabled };
            EnsureEndpointAvailable(state.Sessions, config, deviceId);
            var session = NewSession(config);
            state.Store.Save(Configs(state).Where(item => item.Id != deviceId).Append(config));
            await previous.StopAsync();
            state.Sessions[deviceId] = session;
            if (config.Enabled) EnableSession(session);
            return session.Snapshot();
        });

    public Task<ConnectionSnapshot?> ConnectAsync(string project, string id, bool includeRawBytes = true) =>
        MutateAsync<ConnectionSnapshot?>(project, state =>
        {
            if (!state.Sessions.TryGetValue(id, out var session)) return Task.FromResult<ConnectionSnapshot?>(null);
            SaveEnabled(state, session.Config.Id, true);
            EnableSession(session);
            return Task.FromResult<ConnectionSnapshot?>(session.Snapshot(includeRawBytes: includeRawBytes));
        });

    public Task<ConnectionSnapshot?> DisconnectAsync(string project, string id, bool includeRawBytes = true) =>
        MutateAsync<ConnectionSnapshot?>(project, async state =>
        {
            if (!state.Sessions.TryGetValue(id, out var session)) return null;
            SaveEnabled(state, session.Config.Id, false);
            await session.StopAsync();
            return session.Snapshot(includeRawBytes: includeRawBytes);
        });

    public Task<bool> RemoveAsync(string project, string id) =>
        MutateAsync(project, async state =>
        {
            if (!state.Sessions.TryGetValue(id, out var session)) return false;
            var deviceId = session.Config.Id;
            state.Store.Save(Configs(state).Where(item => item.Id != deviceId));
            await session.StopAsync();
            state.Sessions.TryRemove(deviceId, out _);
            return true;
        });

    private async Task<T> MutateAsync<T>(string project, Func<ProjectState, Task<T>> mutation)
    {
        lock (_lifecycle)
        {
            if (_stopping) throw new S7GatewayStoppingException();
            _activeMutations++;
        }
        try
        {
            var state = EnsureProject(project);
            await state.Mutations.WaitAsync();
            try { return await mutation(state); }
            finally { state.Mutations.Release(); }
        }
        finally
        {
            lock (_lifecycle)
            {
                _activeMutations--;
                if (_activeMutations == 0) _mutationsDrained?.TrySetResult();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            if (_stopping) return Task.CompletedTask;
            _running = true;
            foreach (var project in _projects.Values)
                if (project.IsValueCreated) StartProjectLocked(project.Value);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            if (_shutdown is null)
            {
                _stopping = true;
                _running = false;
                var drain = _activeMutations == 0 ? Task.CompletedTask
                    : (_mutationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                _shutdown = Task.Run(() => StopSessionsAsync(drain));
            }
            return _shutdown.WaitAsync(cancellationToken);
        }
    }

    private async Task StopSessionsAsync(Task drain)
    {
        await drain;
        // 能启动的会话所属项目已经完成懒加载；停机后新的只读加载无需等待。
        var sessions = _projects.Values.Where(project => project.IsValueCreated)
            .SelectMany(project => project.Value.Sessions.Values);
        await Task.WhenAll(sessions.Select(session => session.StopAsync()));
    }

    // 项目会话惰性装载:启动后新注册的项目在首次访问时加载;已越过启动阶段的项目
    // 立即启动其启用中的连接,保证"启动即连"的语义对懒加载项目同样成立。
    private ProjectState EnsureProject(string project)
    {
        var code = ProjectStore.NormalizeCode(project);
        var state = _projects.GetOrAdd(code, key => new Lazy<ProjectState>(() =>
        {
            var loaded = new ProjectState(_stores.For(key));
            foreach (var config in loaded.Store.Load())
                loaded.Sessions[config.Id] = NewSession(config);
            return loaded;
        })).Value;
        if (_running && !state.Started)
        {
            lock (_lifecycle) StartProjectLocked(state);
        }
        return state;
    }

    private void StartProjectLocked(ProjectState state)
    {
        if (!_running || state.Started) return;
        foreach (var session in state.Sessions.Values)
            if (session.Config.Enabled) session.Start();
        state.Started = true;
    }

    private void EnableSession(S7ConnectionSession session)
    {
        lock (_lifecycle)
        {
            // 已接纳的写操作仍能保存启用状态，但停机期间不启动连接。
            if (_stopping) session.Config.Enabled = true;
            else session.Start();
        }
    }

    private static IEnumerable<ConnectionConfig> Configs(ProjectState state) =>
        state.Sessions.Values.Select(session => session.Config);

    private static void SaveEnabled(ProjectState state, string id, bool enabled) =>
        state.Store.Save(Configs(state).Select(config =>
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

public sealed class S7GatewayStoppingException() : InvalidOperationException("PLC 网关正在停止，请稍后重试。");
