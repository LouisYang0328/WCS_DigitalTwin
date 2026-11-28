using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WcsGateway.Data;

/// <summary>
/// 项目建模结构:楼层 + 库区。结构配置先行——作为项目模型元数据下发给
/// 页面/看板/后续建模流程消费,不直接驱动三维场景(场景仍由模板布局决定)。
/// 楼层是全局层表,库区引用楼层(level)表示该库区覆盖哪些层。
/// </summary>
public sealed record FloorConfig(int Level, string Name);

public sealed record ZoneConfig(string Key, string Name, IReadOnlyList<int> Floors, string Description);

public sealed record ProjectModelConfig(IReadOnlyList<FloorConfig> Floors, IReadOnlyList<ZoneConfig> Zones)
{
    public static readonly ProjectModelConfig Empty = new([], []);
}

/// <summary>模型读写请求,字段可空由校验器兜底。</summary>
public sealed class ProjectModelRequest
{
    public List<FloorRequest>? Floors { get; set; }
    public List<ZoneRequest>? Zones { get; set; }

    public sealed class FloorRequest
    {
        public int Level { get; set; }
        public string? Name { get; set; }
    }

    public sealed class ZoneRequest
    {
        public string? Key { get; set; }
        public string? Name { get; set; }
        public List<int>? Floors { get; set; }
        public string? Description { get; set; }
    }
}

public static partial class ProjectModelValidator
{
    public const int MaxFloors = 32;
    public const int MaxZones = 64;
    public const int MaxJsonLength = 8000;

    public static ProjectModelConfig Validate(ProjectModelRequest? request)
    {
        var floors = (request?.Floors ?? [])
            .Select(floor =>
            {
                if (floor.Level is < -5 or > 200)
                    throw new ArgumentException("楼层编号范围为 -5–200(地下层用负数)。");
                var name = (floor.Name ?? "").Trim();
                if (name.Length is < 1 or > 40)
                    throw new ArgumentException($"楼层 {floor.Level} 的名称必填且不超过 40 个字符。");
                return new FloorConfig(floor.Level, name);
            })
            .OrderBy(floor => floor.Level)
            .ToList();
        if (floors.Count is < 1 or > MaxFloors)
            throw new ArgumentException($"至少 1 层、最多 {MaxFloors} 层。");
        if (floors.Select(floor => floor.Level).Distinct().Count() != floors.Count)
            throw new ArgumentException("楼层编号重复。");

        var definedLevels = floors.Select(floor => floor.Level).ToHashSet();
        var zones = (request?.Zones ?? [])
            .Select(zone =>
            {
                var key = (zone.Key ?? "").Trim().ToLowerInvariant();
                if (!ZoneKeyPattern().IsMatch(key))
                    throw new ArgumentException("库区标识需为 2–32 位小写字母、数字或横线。");
                var name = (zone.Name ?? "").Trim();
                if (name.Length is < 1 or > 40)
                    throw new ArgumentException($"库区 {key} 的名称必填且不超过 40 个字符。");
                var levels = (zone.Floors ?? []).Distinct().OrderBy(level => level).ToArray();
                if (levels.Length == 0)
                    throw new ArgumentException($"库区 {name} 至少关联一个楼层。");
                var unknown = levels.Where(level => !definedLevels.Contains(level)).ToArray();
                if (unknown.Length > 0)
                    throw new ArgumentException($"库区 {name} 引用了未定义的楼层:{string.Join(", ", unknown)}。");
                var description = (zone.Description ?? "").Trim();
                if (description.Length > 200)
                    throw new ArgumentException($"库区 {name} 的说明不超过 200 个字符。");
                return new ZoneConfig(key, name, levels, description);
            })
            .OrderBy(zone => zone.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (zones.Count > MaxZones)
            throw new ArgumentException($"库区最多 {MaxZones} 个。");
        if (zones.Select(zone => zone.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zones.Count)
            throw new ArgumentException("库区标识重复。");

        return new ProjectModelConfig(floors, zones);
    }

    /// <summary>解析库中 JSON;缺行/空值回落空结构,坏 JSON 视为数据损坏直接抛出。</summary>
    public static ProjectModelConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ProjectModelConfig.Empty;
        var node = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("项目模型必须是 JSON 对象。");
        var floors = (node["floors"] as JsonArray ?? [])
            .Select(item => new FloorConfig((int)item!["level"]!, (string)item!["name"]!))
            .ToArray();
        var zones = (node["zones"] as JsonArray ?? [])
            .Select(item => new ZoneConfig(
                (string)item!["key"]!,
                (string)item!["name"]!,
                (item!["floors"] as JsonArray ?? []).Select(level => (int)level!).ToArray(),
                (string?)item["description"] ?? ""))
            .ToArray();
        return new ProjectModelConfig(floors, zones);
    }

    public static JsonObject ToJson(ProjectModelConfig model) => new()
    {
        ["floors"] = new JsonArray(model.Floors.Select(floor =>
            (JsonNode)new JsonObject { ["level"] = floor.Level, ["name"] = floor.Name }).ToArray()),
        ["zones"] = new JsonArray(model.Zones.Select(zone =>
            (JsonNode)new JsonObject
            {
                ["key"] = zone.Key,
                ["name"] = zone.Name,
                ["floors"] = new JsonArray(zone.Floors.Select(level => (JsonNode)level).ToArray()),
                ["description"] = zone.Description
            }).ToArray())
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$")]
    private static partial Regex ZoneKeyPattern();
}
