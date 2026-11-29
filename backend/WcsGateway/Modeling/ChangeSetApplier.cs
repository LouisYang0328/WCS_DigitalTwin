using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WcsGateway.Modeling;

/// <summary>
/// 变更集应用器（纯函数，便于单测）。规则：
///   - 只能改结构与参数（position/yawDeg/size/template/params），不能改身份字段 id/kind/floor；
///   - baseVersion 必须与文档版本一致，防止把变更打到错误的基线上；
///   - 字段级 allowedRange 越界即拒绝，不做"夹到边界"的静默修正；
///   - 应用后由调用方再跑 <see cref="SceneDocumentValidator"/>，两步都过才算合格草稿。
/// </summary>
public static partial class ChangeSetApplier
{
    public const int MaxChanges = 500;
    public const int MaxIdempotencyKey = 128;

    /// <summary>可修改字段白名单：身份字段（id/kind/floor）永远不在其中。</summary>
    private static readonly string[] TopLevelFields = ["yawDeg", "templateId", "templateVersion"];

    public static ChangeSetOutcome Apply(JsonObject document, JsonObject changeSet, string expectedProject)
    {
        var issues = new List<ValidationIssue>();
        var applied = 0;

        if (changeSet["schemaVersion"]?.GetValue<int>() != 1)
            issues.Add(Error("CHANGESET_SCHEMA", "$.schemaVersion", "变更集 schemaVersion 必须为 1。"));
        var project = changeSet["projectCode"]?.GetValue<string>() ?? "";
        if (!string.Equals(project, expectedProject, StringComparison.OrdinalIgnoreCase))
            issues.Add(Error("CHANGESET_PROJECT", "$.projectCode", $"变更集归属项目 {project} 与请求项目 {expectedProject} 不一致。"));
        var key = changeSet["idempotencyKey"]?.GetValue<string>() ?? "";
        if (key.Length < 8 || key.Length > MaxIdempotencyKey)
            issues.Add(Error("CHANGESET_IDEMPOTENCY", "$.idempotencyKey", $"幂等键需为 8–{MaxIdempotencyKey} 个字符。"));
        if (changeSet["changeSetId"]?.GetValue<string>() is not { Length: > 0 })
            issues.Add(Error("CHANGESET_ID", "$.changeSetId", "缺少变更集标识。"));
        if (changeSet["author"]?.GetValue<string>() is not { Length: > 0 })
            issues.Add(Error("CHANGESET_AUTHOR", "$.author", "缺少变更作者。"));

        var baseVersion = changeSet["baseVersion"]?.GetValue<string>() ?? "";
        var documentVersion = document["version"]?.GetValue<string>() ?? "";
        if (baseVersion != documentVersion)
            issues.Add(Error("CHANGESET_BASE", "$.baseVersion",
                $"基线版本 {baseVersion} 与当前文档版本 {documentVersion} 不一致，请刷新后重试。"));
        if (issues.Count > 0) return new ChangeSetOutcome(null, issues, 0);

        var changes = changeSet["changes"] as JsonArray;
        if (changes is null || changes.Count == 0)
            issues.Add(Error("CHANGESET_EMPTY", "$.changes", "变更集没有内容。"));
        else if (changes.Count > MaxChanges)
            issues.Add(Error("CHANGESET_SIZE", "$.changes", $"单个变更集最多 {MaxChanges} 条变更。"));
        if (changes is null) return new ChangeSetOutcome(null, issues, 0);

        var target = (JsonObject)document.DeepClone();
        var objects = (target["objects"] as JsonArray) ?? [];
        var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in objects)
            if (node is JsonObject item && item["id"]?.GetValue<string>() is { } id)
                byId[id] = item;

        for (var index = 0; index < changes.Count; index++)
        {
            var path = $"$.changes[{index}]";
            if (changes[index] is not JsonObject change) continue;
            var objectId = change["objectId"]?.GetValue<string>() ?? "";
            var field = change["field"]?.GetValue<string>() ?? "";
            if (!byId.TryGetValue(objectId, out var instance))
            {
                issues.Add(Error("CHANGESET_OBJECT_MISSING", path, $"对象不存在：{objectId}", objectId));
                continue;
            }
            if (!IsWritableField(field, out var reason))
            {
                issues.Add(Error("CHANGESET_FIELD", path, reason, objectId));
                continue;
            }
            var after = change["after"];
            if (after is null)
            {
                issues.Add(Error("CHANGESET_VALUE", path, $"字段 {field} 缺少新值。", objectId));
                continue;
            }
            if (change["allowedRange"] is JsonArray range && range.Count == 2 &&
                TryNumber(after, out var value) && TryNumber(range[0]!, out var min) && TryNumber(range[1]!, out var max))
            {
                if (value < min || value > max)
                {
                    issues.Add(Error("CHANGESET_RANGE", path,
                        $"字段 {field} 的值 {value} 超出允许范围 [{min}, {max}]。", objectId));
                    continue;
                }
            }
            if (!TryApply(instance, field, after, out var applyError))
            {
                issues.Add(Error("CHANGESET_VALUE", path, applyError, objectId));
                continue;
            }
            applied += 1;
        }

        if (issues.Any(issue => issue.Severity == "error")) return new ChangeSetOutcome(null, issues, 0);
        return new ChangeSetOutcome(target, issues, applied);
    }

    private static bool IsWritableField(string field, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(field)) { reason = "缺少字段路径。"; return false; }
        if (field is "id" or "kind" or "floor" || field.StartsWith("source.", StringComparison.Ordinal))
        {
            reason = $"字段 {field} 属于对象身份/来源，不允许通过变更集修改。";
            return false;
        }
        if (TopLevelFields.Contains(field)) return true;
        if (field.StartsWith("params.", StringComparison.Ordinal) && ParameterKey().IsMatch(field))
            return true;
        if (PositionField().IsMatch(field) || SizeField().IsMatch(field)) return true;
        reason = $"字段 {field} 不在可修改范围内（position.*/size.*/yawDeg/templateId/templateVersion/params.*）。";
        return false;
    }

    private static bool TryApply(JsonObject instance, string field, JsonNode value, out string error)
    {
        error = "";
        if (field.StartsWith("params.", StringComparison.Ordinal))
        {
            instance["params"] ??= new JsonObject();
            if (instance["params"] is not JsonObject parameters)
            {
                error = "对象 params 不是对象，无法写入参数。";
                return false;
            }
            parameters[field["params.".Length..]] = value.DeepClone();
            return true;
        }
        if (field.StartsWith("position.", StringComparison.Ordinal) || field.StartsWith("size.", StringComparison.Ordinal))
        {
            var (containerName, key) = (field[..field.IndexOf('.')], field[(field.IndexOf('.') + 1)..]);
            instance[containerName] ??= new JsonObject();
            if (instance[containerName] is not JsonObject container)
            {
                error = $"对象 {containerName} 不是对象结构。";
                return false;
            }
            if (!TryNumber(value, out var number))
            {
                error = $"{field} 必须是数值。";
                return false;
            }
            if (!double.IsFinite(number) || Math.Abs(number) > 10000)
            {
                error = $"{field} 的数值超出合理范围。";
                return false;
            }
            container[key] = number;
            return true;
        }
        if (field is "templateId" or "templateVersion")
        {
            if (value.GetValueKind() != System.Text.Json.JsonValueKind.String)
            {
                error = $"{field} 必须是字符串。";
                return false;
            }
            instance[field] = value.GetValue<string>();
            return true;
        }
        // yawDeg
        if (!TryNumber(value, out var yaw))
        {
            error = "yawDeg 必须是数值。";
            return false;
        }
        if (!double.IsFinite(yaw) || Math.Abs(yaw) > 3600)
        {
            error = "yawDeg 超出 ±3600°。";
            return false;
        }
        instance["yawDeg"] = yaw;
        return true;
    }

    /// <summary>JSON 数字可能是 int/long/double，统一按文本解析避免类型转换异常。</summary>
    private static bool TryNumber(JsonNode node, out double value)
    {
        value = 0;
        if (node.GetValueKind() != System.Text.Json.JsonValueKind.Number) return false;
        return double.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static ValidationIssue Error(string code, string path, string message, string? objectId = null) =>
        new("error", code, path, message, objectId);

    [GeneratedRegex(@"^position\.[xyz]$|^size\.(width|length|height)$")]
    private static partial Regex PositionField();

    [GeneratedRegex(@"^size\.(width|length|height)$")]
    private static partial Regex SizeField();

    [GeneratedRegex(@"^params\.[A-Za-z][A-Za-z0-9._]{0,63}$")]
    private static partial Regex ParameterKey();
}

public sealed record ChangeSetOutcome(JsonObject? Document, IReadOnlyList<ValidationIssue> Issues, int Applied)
{
    public bool Ok => Document is not null;
}
