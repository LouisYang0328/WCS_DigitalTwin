using System.Text;
using System.Text.Json;
using WcsGateway.Data;

namespace WcsGateway.Configuration;

/// <summary>
/// 集成互联配置的本地持久化,与 PLC 连接配置同约定:版本化 JSON + 原子写,
/// 文件损坏直接启动失败,避免静默清空现场配置。密码只存服务端文件,
/// 接口层负责脱敏,本存储不做裁剪。
/// </summary>
public sealed class IntegrationConfigStore(string filePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record Store(int Version, IReadOnlyList<IntegrationConfig> Integrations);
    private readonly object _gate = new();
    private List<IntegrationConfig>? _cache;

    public IReadOnlyList<IntegrationConfig> List()
    {
        lock (_gate)
        {
            _cache ??= Load();
            return _cache.ToArray();
        }
    }

    public IntegrationConfig? Find(string id) =>
        List().FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    public IntegrationConfig Add(IntegrationConfig config)
    {
        lock (_gate)
        {
            var items = Load().ToList();
            if (items.Any(item => string.Equals(item.Id, config.Id, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("集成标识重复,请刷新后重试。");
            items.Add(config);
            Persist(items);
            return config;
        }
    }

    public IntegrationConfig? Update(string id, Func<IntegrationConfig, IntegrationConfig> mutate)
    {
        lock (_gate)
        {
            var items = Load().ToList();
            var index = items.FindIndex(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;
            items[index] = mutate(items[index]) with { Id = items[index].Id };
            Persist(items);
            return items[index];
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var items = Load().ToList();
            var removed = items.RemoveAll(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) Persist(items);
            return removed;
        }
    }

    private List<IntegrationConfig> Load()
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(filePath))
        {
            _cache = [];
            return _cache;
        }
        var store = JsonSerializer.Deserialize<Store>(File.ReadAllText(filePath), JsonOptions);
        if (store is null || store.Version != 1 || store.Integrations is null)
            throw new InvalidDataException("集成互联配置版本必须为 1,并包含 integrations 数组。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in store.Integrations)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || !ids.Add(item.Id))
                throw new InvalidDataException("集成互联配置含空标识或重复标识。");
            if (!IntegrationTypes.IsSupported(item.Type))
                throw new InvalidDataException($"集成 {item.Name} 的类型不受支持:{item.Type}。");
        }
        _cache = store.Integrations.ToList();
        return _cache;
    }

    private void Persist(List<IntegrationConfig> items)
    {
        var fullPath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var tempFile = fullPath + ".tmp";
        try
        {
            using (var stream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                    new Store(1, items.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray()),
                    JsonOptions));
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempFile, fullPath, overwrite: true);
            _cache = items;
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
