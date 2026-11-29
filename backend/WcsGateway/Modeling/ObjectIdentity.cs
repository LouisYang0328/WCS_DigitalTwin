using System.Text.RegularExpressions;

namespace WcsGateway.Modeling;

/// <summary>
/// 稳定对象身份规则(与 assets/js/scene/object-identity.js 一致):
/// <c>项目:楼层:类型:来源编号</c>,例如 <c>default:1:conveyor:1028</c>。
/// 来源编号取图纸设备编号,是唯一跨版本稳定的锚点;CAD handle、文字位置和邻近几何
/// 只能作匹配证据,不能单独保证身份连续。跨层机构楼层位写 <c>*</c>,只允许一个实例。
/// </summary>
public static partial class ObjectIdentity
{
    public const string AnyFloor = "*";

    public static readonly IReadOnlyList<string> Kinds =
        ["conveyor", "rack", "crane", "wall", "column", "placeholder"];

    public static string NormalizeSource(string? raw)
    {
        var text = Regex.Replace((raw ?? "").Trim(), "\\s+", "-").ToUpperInvariant();
        if (!SourcePattern().IsMatch(text))
            throw new ArgumentException($"来源编号不合法:{raw}(允许字母、数字、. _ -,最长 32 位,以字母或数字开头)。");
        return text;
    }

    public static string Build(string project, object? floor, string kind, string? source)
    {
        project = (project ?? "").Trim().ToLowerInvariant();
        if (!ProjectPattern().IsMatch(project))
            throw new ArgumentException($"项目编码不合法:{project}。");
        var normalizedKind = (kind ?? "").Trim().ToLowerInvariant();
        if (!Kinds.Contains(normalizedKind))
            throw new ArgumentException($"对象类型不合法:{kind};可用:{string.Join("、", Kinds)}。");
        var floorText = string.Equals(floor?.ToString(), AnyFloor, StringComparison.Ordinal)
            ? AnyFloor
            : Convert.ToInt64(floor ?? 0).ToString();
        return $"{project}:{floorText}:{normalizedKind}:{NormalizeSource(source)}";
    }

    public static ObjectIdentityParts? Parse(string? id)
    {
        var parts = (id ?? "").Split(':');
        if (parts.Length != 4) return null;
        var (project, floor, kind, source) = (parts[0], parts[1], parts[2], parts[3]);
        if (!ProjectPattern().IsMatch(project) || !FloorPattern().IsMatch(floor) ||
            !Kinds.Contains(kind) || !SourcePattern().IsMatch(source)) return null;
        return new ObjectIdentityParts(project, floor == AnyFloor ? AnyFloor : floor, kind, source,
            floor == AnyFloor);
    }

    public static ObjectIdentityParts Require(string? id) =>
        Parse(id) ?? throw new ArgumentException($"对象 ID 不符合稳定身份规则:{id}。");

    public static string CrossFloorId(string project, string kind, string? source) =>
        Build(project, AnyFloor, kind, source);

    /// <summary>同一场景内 ID 不得重复;跨层机构不得按楼层重复出现。</summary>
    public static IdentityAudit Audit(IEnumerable<SceneObject> objects)
    {
        var duplicates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var crossFloor = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in objects)
        {
            if (string.IsNullOrWhiteSpace(item.Id)) { duplicates.Add(""); continue; }
            if (!seen.Add(item.Id)) duplicates.Add(item.Id);
            if (item.Floor == AnyFloor)
            {
                var key = $"{item.Kind}:{item.Source?.DrawingNo}";
                crossFloor[key] = crossFloor.GetValueOrDefault(key) + 1;
            }
        }
        var repeats = crossFloor.Where(pair => pair.Value > 1).Select(pair => pair.Key).ToArray();
        return new IdentityAudit(duplicates.Count == 0 && repeats.Length == 0, duplicates, repeats);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$")]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^(\\*|-?\\d{1,3})$")]
    private static partial Regex FloorPattern();

    [GeneratedRegex("^[A-Z0-9][A-Z0-9._-]{0,31}$")]
    private static partial Regex SourcePattern();
}

public sealed record ObjectIdentityParts(string Project, string Floor, string Kind, string Source, bool CrossFloor);

public sealed record IdentityAudit(bool Ok, IReadOnlyList<string> Duplicates, IReadOnlyList<string> CrossFloorRepeats);
