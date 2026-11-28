using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WcsGateway.Modeling;

public sealed record SceneFloor(int Level, string Name, double Elevation);

public sealed record SceneSize(double Width, double Length, double Height);

public sealed record SceneObjectSource(string? DrawingNo, string? Handle, string? Entity, string? Layer);

public sealed record SceneObject(string Id, string Kind, string Floor, string TemplateId, string TemplateVersion,
    ScenePoint Position, double YawDeg, SceneSize Size, JsonObject? Params, SceneObjectSource? Source,
    IReadOnlyList<string> Assumed);

public sealed record SceneDocumentSource(string? AssetId, string Kind, string? Hash, string? Note);

public sealed record SceneDocument(int SchemaVersion, string ProjectCode, string SceneId, string Version,
    string Status, SceneDocumentSource? Source, SceneCrs Coordinates, IReadOnlyList<SceneFloor> Floors,
    IReadOnlyList<SceneObject> Objects, IReadOnlyList<string> Warnings);

public sealed record SceneValidationResult(SceneDocument? Document, ValidationReport Report);

/// <summary>
/// SceneDocument V1 校验器。只做结构与业务边界校验,不做"这个模型是否正确"的判断;
/// 结构性问题(error)阻断草稿写入,可继续但需人工确认的问题(warning)随报告下发。
/// 未知字段一律保留:后续版本新增字段不应让旧服务直接拒绝整份文档。
/// </summary>
public static partial class SceneDocumentValidator
{
    public const int SupportedSchema = 1;
    public const int MaxObjects = 20000;
    public const int MaxFloors = 32;
    private const int MaxParamsLength = 4000;

    public static SceneValidationResult Validate(JsonNode? node, string? expectedProject = null,
        int maxObjects = MaxObjects)
    {
        var issues = new List<ValidationIssue>();
        if (node is not JsonObject root)
        {
            issues.Add(Error("SCENE_ROOT", "$", "场景文档必须是 JSON 对象。"));
            return new SceneValidationResult(null, ValidationReport.Create("scene-document", issues, 0));
        }

        var schemaVersion = Int(root, "schemaVersion", "$.schemaVersion", issues);
        if (schemaVersion is not null && schemaVersion != SupportedSchema)
            issues.Add(Error("SCENE_SCHEMA", "$.schemaVersion",
                $"不支持的 schemaVersion {schemaVersion};当前服务支持 {SupportedSchema}。"));

        var projectCode = Text(root, "projectCode", "$.projectCode", issues, required: true);
        if (projectCode is not null && !ProjectPattern().IsMatch(projectCode))
            issues.Add(Error("SCENE_PROJECT", "$.projectCode", "项目编码需为 2–32 位小写字母、数字或横线。"));
        if (projectCode is not null && expectedProject is not null &&
            !string.Equals(projectCode, expectedProject, StringComparison.OrdinalIgnoreCase))
            issues.Add(Error("SCENE_PROJECT_MISMATCH", "$.projectCode",
                $"文档归属项目 {projectCode} 与请求项目 {expectedProject} 不一致。"));

        var sceneId = Text(root, "sceneId", "$.sceneId", issues, required: true);
        if (sceneId is not null && !SceneIdPattern().IsMatch(sceneId))
            issues.Add(Error("SCENE_ID", "$.sceneId", "sceneId 需为 1–64 位小写字母、数字或 . _ -。"));

        var version = Text(root, "version", "$.version", issues, required: true);
        if (version is not null && version.Length > 64)
            issues.Add(Error("SCENE_VERSION", "$.version", "版本标识最长 64 个字符。"));

        var status = Text(root, "status", "$.status", issues, required: true);
        if (status is not null && status is not ("draft" or "published"))
            issues.Add(Error("SCENE_STATUS", "$.status", "状态只能是 draft 或 published。"));

        var coordinates = ReadCoordinates(root["coordinates"], issues);
        var floors = ReadFloors(root["floors"], issues);
        var objects = ReadObjects(root["objects"], projectCode, floors, maxObjects, issues);

        if (objects.Count > 0)
        {
            var audit = ObjectIdentity.Audit(objects);
            foreach (var duplicate in audit.Duplicates)
                issues.Add(duplicate.Length == 0
                    ? Error("SCENE_OBJECT_ID", "$.objects", "对象缺少稳定 ID。")
                    : Error("SCENE_DUPLICATE", "$.objects", $"对象 ID 重复:{duplicate}。", duplicate));
            foreach (var repeat in audit.CrossFloorRepeats)
                issues.Add(Error("SCENE_CROSS_FLOOR_DUPLICATE", "$.objects",
                    $"跨层机构被重复实例化:{repeat};跨层设备只能有一个运行实例。"));
        }

        var warnings = ReadStringArray(root["warnings"], "$.warnings", issues);
        var source = ReadSource(root["source"], issues);

        var report = ValidationReport.Create("scene-document", issues, objects.Count);
        if (report.Status == "fail") return new SceneValidationResult(null, report);
        var document = new SceneDocument(schemaVersion ?? SupportedSchema, projectCode ?? "", sceneId ?? "",
            version ?? "", status ?? "draft", source, coordinates, floors, objects, warnings);
        return new SceneValidationResult(document, report);
    }

    private static SceneCrs ReadCoordinates(JsonNode? node, List<ValidationIssue> issues)
    {
        var fallback = SceneCoordinates.CreateCrs();
        if (node is not JsonObject raw)
        {
            issues.Add(Error("SCENE_CRS", "$.coordinates", "缺少坐标契约 coordinates。"));
            return fallback;
        }
        try
        {
            // offset 可选：缺省即原点；给了就必须是合法的 {x,y,z}，不能静默按 0 处理。
            var offset = raw["offset"] is null ? ScenePoint.Origin
                : ReadPoint(raw["offset"], "$.coordinates.offset", issues) ?? ScenePoint.Origin;
            return SceneCoordinates.CreateCrs(
                raw["cadUnit"]?.GetValue<string>() ?? "mm",
                Number(raw, "cadScale", "$.coordinates.cadScale", issues),
                Number(raw, "rotationDeg", "$.coordinates.rotationDeg", issues) ?? 0,
                offset,
                Number(raw, "floorElevation", "$.coordinates.floorElevation", issues) ?? 0,
                raw["cadFlipY"]?.GetValue<bool>() ?? true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            issues.Add(Error("SCENE_CRS", "$.coordinates", ex.Message));
            return fallback;
        }
    }

    private static List<SceneFloor> ReadFloors(JsonNode? node, List<ValidationIssue> issues)
    {
        var floors = new List<SceneFloor>();
        if (node is not JsonArray array)
        {
            issues.Add(Error("SCENE_FLOORS", "$.floors", "缺少楼层清单 floors。"));
            return floors;
        }
        if (array.Count is 0 or > MaxFloors)
            issues.Add(Error("SCENE_FLOORS", "$.floors", $"楼层数量需在 1–{MaxFloors} 之间。"));
        var levels = new HashSet<int>();
        for (var index = 0; index < array.Count; index++)
        {
            var path = $"$.floors[{index}]";
            if (array[index] is not JsonObject entry)
            {
                issues.Add(Error("SCENE_FLOOR", path, "楼层必须是对象。"));
                continue;
            }
            var level = Int(entry, "level", $"{path}.level", issues);
            if (level is null) continue;
            if (level is < -5 or > 200)
                issues.Add(Error("SCENE_FLOOR_LEVEL", $"{path}.level", $"楼层号需在 -5–200 之间,收到 {level}。"));
            if (!levels.Add(level.Value))
                issues.Add(Error("SCENE_FLOOR_LEVEL", $"{path}.level", $"楼层号重复:{level}。"));
            var name = Text(entry, "name", $"{path}.name", issues, required: true) ?? $"L{level}";
            if (name.Length > 40)
                issues.Add(Error("SCENE_FLOOR_NAME", $"{path}.name", "楼层名称最长 40 个字符。"));
            var elevation = Number(entry, "elevation", $"{path}.elevation", issues) ?? 0;
            if (Math.Abs(elevation) > 200)
                issues.Add(Error("SCENE_FLOOR_ELEVATION", $"{path}.elevation", "楼层标高超出 ±200m。"));
            floors.Add(new SceneFloor(level.Value, name, elevation));
        }
        return floors;
    }

    private static List<SceneObject> ReadObjects(JsonNode? node, string? projectCode, List<SceneFloor> floors,
        int maxObjects, List<ValidationIssue> issues)
    {
        var objects = new List<SceneObject>();
        if (node is not JsonArray array)
        {
            issues.Add(Error("SCENE_OBJECTS", "$.objects", "缺少对象清单 objects。"));
            return objects;
        }
        if (array.Count > maxObjects)
        {
            issues.Add(Error("SCENE_OBJECTS", "$.objects", $"对象数量 {array.Count} 超出上限 {maxObjects}。"));
            return objects;
        }
        var knownFloors = floors.Select(floor => floor.Level.ToString()).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < array.Count; index++)
        {
            var path = $"$.objects[{index}]";
            if (array[index] is not JsonObject entry)
            {
                issues.Add(Error("SCENE_OBJECT", path, "对象必须是 JSON 对象。"));
                continue;
            }
            var id = Text(entry, "id", $"{path}.id", issues, required: true);
            var parsed = id is null ? null : ObjectIdentity.Parse(id);
            if (id is not null && parsed is null)
            {
                issues.Add(Error("SCENE_OBJECT_ID", $"{path}.id", $"对象 ID 不符合稳定身份规则:{id}。", id));
                continue;
            }
            if (parsed is not null && projectCode is not null &&
                !string.Equals(parsed.Project, projectCode, StringComparison.OrdinalIgnoreCase))
                issues.Add(Error("SCENE_OBJECT_ID", $"{path}.id",
                    $"对象 ID 归属项目 {parsed.Project},与文档项目 {projectCode} 不一致。", id));

            var kind = Text(entry, "kind", $"{path}.kind", issues, required: true);
            if (kind is not null && parsed is not null && !string.Equals(kind, parsed.Kind, StringComparison.Ordinal))
                issues.Add(Error("SCENE_OBJECT_KIND", $"{path}.kind",
                    $"类型 {kind} 与 ID 中的类型 {parsed.Kind} 不一致。", id));
            if (kind is not null && !ObjectIdentity.Kinds.Contains(kind))
                issues.Add(Error("SCENE_OBJECT_KIND", $"{path}.kind",
                    $"未知对象类型 {kind};可用:{string.Join("、", ObjectIdentity.Kinds)}。", id));

            var floor = Text(entry, "floor", $"{path}.floor", issues, required: true);
            var floorText = floor ?? "";
            if (floor is not null && parsed is not null)
            {
                if (parsed.CrossFloor && floorText != ObjectIdentity.AnyFloor)
                    issues.Add(Error("SCENE_OBJECT_FLOOR", $"{path}.floor",
                        "跨层设备的楼层位必须是 *。", id));
                if (!parsed.CrossFloor && !string.Equals(floorText, parsed.Floor, StringComparison.Ordinal))
                    issues.Add(Error("SCENE_OBJECT_FLOOR", $"{path}.floor",
                        $"楼层 {floorText} 与 ID 中的楼层 {parsed.Floor} 不一致。", id));
            }
            if (floorText != ObjectIdentity.AnyFloor && floorText.Length > 0 && !knownFloors.Contains(floorText))
                issues.Add(Error("SCENE_OBJECT_FLOOR", $"{path}.floor",
                    $"楼层 {floorText} 未在 floors 中定义。", id));

            var templateId = Text(entry, "templateId", $"{path}.templateId", issues, required: true);
            if (templateId is not null && !TemplatePattern().IsMatch(templateId))
                issues.Add(Error("SCENE_OBJECT_TEMPLATE", $"{path}.templateId",
                    "模板标识需为 1–32 位小写字母、数字或横线。", id));
            var templateVersion = Text(entry, "templateVersion", $"{path}.templateVersion", issues, required: true);
            if (templateVersion is not null && !VersionPattern().IsMatch(templateVersion))
                issues.Add(Error("SCENE_OBJECT_TEMPLATE", $"{path}.templateVersion",
                    $"模板版本需为 主.次.修订 三段数字,收到 {templateVersion}。", id));

            var position = ReadPoint(entry["position"], $"{path}.position", issues) ?? ScenePoint.Origin;
            var size = ReadSize(entry["size"], $"{path}.size", issues);
            var yaw = Number(entry, "yawDeg", $"{path}.yawDeg", issues) ?? 0;
            if (Math.Abs(yaw) > 3600)
                issues.Add(Error("SCENE_OBJECT_YAW", $"{path}.yawDeg", "yaw 超出 ±3600°。", id));

            JsonObject? parameters = null;
            if (entry["params"] is JsonObject rawParams)
            {
                if (rawParams.ToJsonString().Length > MaxParamsLength)
                    issues.Add(Error("SCENE_OBJECT_PARAMS", $"{path}.params",
                        $"参数体积超出 {MaxParamsLength} 字符。", id));
                else parameters = rawParams;
            }
            else if (entry["params"] is not null)
                issues.Add(Error("SCENE_OBJECT_PARAMS", $"{path}.params", "params 必须是 JSON 对象。", id));

            var assumed = ReadStringArray(entry["assumed"], $"{path}.assumed", issues);
            if (assumed.Count > 12)
                issues.Add(Error("SCENE_OBJECT_ASSUMED", $"{path}.assumed", "假定值标记最多 12 项。", id));

            objects.Add(new SceneObject(id ?? "", kind ?? "", floorText, templateId ?? "",
                templateVersion ?? "", position, yaw, size, parameters,
                ReadObjectSource(entry["source"]), assumed));
        }
        return objects;
    }

    private static SceneObjectSource? ReadObjectSource(JsonNode? node)
    {
        if (node is not JsonObject raw) return null;
        string? Pick(string key) => raw[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        return new SceneObjectSource(Pick("drawingNo"), Pick("handle"), Pick("entity"), Pick("layer"));
    }

    private static SceneDocumentSource? ReadSource(JsonNode? node, List<ValidationIssue> issues)
    {
        if (node is null) return null;
        if (node is not JsonObject raw)
        {
            issues.Add(Error("SCENE_SOURCE", "$.source", "source 必须是对象。"));
            return null;
        }
        string? Pick(string key) => raw[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var kind = Pick("kind") ?? "manual";
        if (kind is not ("dxf" or "legacy-layout" or "manual"))
            issues.Add(new ValidationIssue("warning", "SCENE_SOURCE_KIND", "$.source.kind",
                $"来源类型 {kind} 不在已知集合 (dxf/legacy-layout/manual)。", null));
        return new SceneDocumentSource(Pick("assetId"), kind, Pick("hash"), Pick("note"));
    }

    private static ScenePoint? ReadPoint(JsonNode? node, string path, List<ValidationIssue> issues)
    {
        if (node is not JsonObject raw)
        {
            issues.Add(Error("SCENE_POINT", path, "坐标必须是对象 {x, y, z}。"));
            return null;
        }
        var x = Number(raw, "x", $"{path}.x", issues);
        var y = Number(raw, "y", $"{path}.y", issues);
        var z = Number(raw, "z", $"{path}.z", issues);
        if (x is null || y is null || z is null) return null;
        return new ScenePoint(x.Value, y.Value, z.Value);
    }

    private static SceneSize ReadSize(JsonNode? node, string path, List<ValidationIssue> issues)
    {
        var fallback = new SceneSize(1, 1, 1);
        if (node is not JsonObject raw)
        {
            issues.Add(Error("SCENE_SIZE", path, "尺寸必须是对象 {width, length, height}。"));
            return fallback;
        }
        var width = Number(raw, "width", $"{path}.width", issues) ?? 1;
        var length = Number(raw, "length", $"{path}.length", issues) ?? 1;
        var height = Number(raw, "height", $"{path}.height", issues) ?? 1;
        foreach (var (value, name) in new[] { (width, "width"), (length, "length"), (height, "height") })
        {
            if (value is <= 0 or > 500)
                issues.Add(Error("SCENE_SIZE", $"{path}.{name}", $"{name} 需在 0–500m 之间,收到 {value}。"));
        }
        return new SceneSize(width, length, height);
    }

    private static string? Text(JsonObject node, string key, string path, List<ValidationIssue> issues,
        bool required = false)
    {
        if (node[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            return text;
        if (required) issues.Add(Error("SCENE_REQUIRED", path, $"缺少必填字段 {key}。"));
        return null;
    }

    private static int? Int(JsonObject node, string key, string path, List<ValidationIssue> issues)
    {
        if (node[key] is not JsonValue value)
        {
            issues.Add(Error("SCENE_REQUIRED", path, $"缺少必填字段 {key}。"));
            return null;
        }
        if (value.TryGetValue<int>(out var number)) return number;
        if (value.TryGetValue<double>(out var fractional) && Math.Abs(fractional % 1) < 1e-9)
            return (int)fractional;
        issues.Add(Error("SCENE_TYPE", path, $"{key} 必须是整数。"));
        return null;
    }

    private static double? Number(JsonObject node, string key, string path, List<ValidationIssue> issues)
    {
        if (node[key] is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return number;
        issues.Add(Error("SCENE_TYPE", path, $"{key} 必须是有限数值,收到 {value}。"));
        return null;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonNode? node, string path, List<ValidationIssue> issues)
    {
        if (node is null) return [];
        if (node is not JsonArray array)
        {
            issues.Add(new ValidationIssue("warning", "SCENE_TYPE", path, "应为字符串数组,已忽略。", null));
            return [];
        }
        var values = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text)) values.Add(text);
            else issues.Add(new ValidationIssue("warning", "SCENE_TYPE", path, "数组元素必须是字符串。", null));
        }
        return values;
    }

    private static ValidationIssue Error(string code, string path, string message, string? objectId = null) =>
        new("error", code, path, message, objectId);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,31}$")]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex SceneIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex TemplatePattern();

    [GeneratedRegex("^\\d+\\.\\d+\\.\\d+$")]
    private static partial Regex VersionPattern();
}

/// <summary>发布/导入可复用的校验报告;错误码与路径固定,便于前端定位和回归比对。</summary>
public sealed record ValidationIssue(string Severity, string Code, string Path, string Message, string? ObjectId);

public sealed record ValidationSummary(int Errors, int Warnings, int Objects);

public sealed record ValidationReport(int SchemaVersion, string Target, string Status, DateTimeOffset CheckedAt,
    IReadOnlyList<ValidationIssue> Issues, ValidationSummary Summary)
{
    public const int CurrentSchema = 1;

    public static ValidationReport Create(string target, IReadOnlyList<ValidationIssue> issues, int objects)
    {
        var errors = issues.Count(issue => issue.Severity == "error");
        var warnings = issues.Count(issue => issue.Severity == "warning");
        var status = errors > 0 ? "fail" : warnings > 0 ? "warning" : "pass";
        return new ValidationReport(CurrentSchema, target, status, DateTimeOffset.UtcNow, issues,
            new ValidationSummary(errors, warnings, objects));
    }
}
