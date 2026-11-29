namespace WcsGateway.Modeling;

/// <summary>
/// 场景坐标契约（与服务端校验、Worker、前端 assets/js/scene/coordinates.js 一致）：
/// 米制、Y 轴向上、右手系；平面 CAD 的 X 向右、Y 向上，因此 CAD 的 Y 翻到世界 -Z。
/// 旋转只有绕世界 Y 轴的 yaw（逆时针为正），四元数按 three.js 的 (x, y, z, w) 顺序输出。
/// PLC 标定描述设备内部运动（脉冲/零点），单位与零点由设备决定，不能与场景米制混用。
/// </summary>
public static class SceneCoordinates
{
    public const int ContractVersion = 1;
    /// <summary>数值目标：干净矢量样本的关键点偏差 ≤5mm。</summary>
    public const double DefaultTolerance = 0.005;

    public static readonly IReadOnlyDictionary<string, double> UnitScale =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["mm"] = 0.001, ["cm"] = 0.01, ["m"] = 1.0,
            // plan = 图纸单位（旧平面图按 40m/1329 单位折算），必须显式给 cadScale。
            ["plan"] = 1.0
        };

    public static SceneCrs CreateCrs(string? cadUnit = "mm", double? cadScale = null, double rotationDeg = 0,
        ScenePoint? offset = null, double floorElevation = 0, bool cadFlipY = true)
    {
        var unit = string.IsNullOrWhiteSpace(cadUnit) ? "mm" : cadUnit.Trim().ToLowerInvariant();
        if (!UnitScale.TryGetValue(unit, out var unitScale))
            throw new ArgumentException($"不支持的长度单位 {cadUnit};可用:mm、cm、m、plan。");
        if (unit == "plan" && cadScale is null)
            throw new ArgumentException("平面图单位(plan)必须显式给出 cadScale,不能按 1:1 猜测。");
        var scale = cadScale ?? unitScale;
        if (!(scale > 0)) throw new ArgumentException("cadScale 必须大于 0。");
        if (!double.IsFinite(rotationDeg)) throw new ArgumentException("rotationDeg 必须是有限数值。");
        if (!double.IsFinite(floorElevation)) throw new ArgumentException("floorElevation 必须是有限数值。");
        var origin = offset ?? new ScenePoint(0, 0, 0);
        RequireFinite(origin, "offset");
        return new SceneCrs(ContractVersion, "m", "Y", "right", "deg-ccw", unit, scale, cadFlipY,
            rotationDeg, origin, floorElevation);
    }

    /// <summary>绕世界 Y 轴旋转,与 three.js Object3D.rotation.y 一致。</summary>
    public static ScenePoint RotateXZ(double x, double z, double deg)
    {
        if (deg == 0) return new ScenePoint(x, 0, z);
        var rad = deg * Math.PI / 180;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return new ScenePoint(x * cos + z * sin, 0, -x * sin + z * cos);
    }

    public static ScenePoint CadToWorld(ScenePoint cad, SceneCrs crs)
    {
        RequireFinite(cad, "cad");
        var planarX = cad.X * crs.CadScale;
        var planarY = cad.Y * crs.CadScale;
        var rotated = RotateXZ(planarX, crs.CadFlipY ? -planarY : planarY, crs.RotationDeg);
        return new ScenePoint(
            rotated.X + crs.Offset.X,
            cad.Z * crs.CadScale + crs.Offset.Y + crs.FloorElevation,
            rotated.Z + crs.Offset.Z);
    }

    public static ScenePoint WorldToCad(ScenePoint world, SceneCrs crs)
    {
        RequireFinite(world, "world");
        var planar = RotateXZ(world.X - crs.Offset.X, world.Z - crs.Offset.Z, -crs.RotationDeg);
        return new ScenePoint(
            planar.X / crs.CadScale,
            (crs.CadFlipY ? -planar.Z : planar.Z) / crs.CadScale,
            (world.Y - crs.Offset.Y - crs.FloorElevation) / crs.CadScale);
    }

    /// <summary>yaw 角(度) → three.js 顺序的四元数 (x, y, z, w),不做欧拉角拼接。</summary>
    public static SceneQuaternion YawQuaternion(double yawDeg)
    {
        if (!double.IsFinite(yawDeg)) throw new ArgumentException("yaw 必须是有限数值。");
        var rad = yawDeg * Math.PI / 180;
        return new SceneQuaternion(0, Math.Sin(rad / 2), 0, Math.Cos(rad / 2));
    }

    /// <summary>
    /// 控制点核对:成对的 CAD 点与世界点,按给定坐标契约换算后比较。
    /// 没有控制点时状态为 unverified,不能与"全部通过"混为一谈——这是导入报告里最容易造假的一格。
    /// </summary>
    public static ControlPointReport CheckControlPoints(IReadOnlyList<ControlPointPair> pairs,
        SceneCrs crs, double tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(crs);
        if (!(tolerance > 0)) throw new ArgumentException("tolerance 必须大于 0。");
        var items = new List<ControlPointCheck>();
        for (var index = 0; index < pairs.Count; index++)
        {
            var pair = pairs[index];
            var expected = CadToWorld(pair.Cad, crs);
            var deviation = Math.Sqrt(
                Math.Pow(expected.X - pair.World.X, 2) +
                Math.Pow(expected.Y - pair.World.Y, 2) +
                Math.Pow(expected.Z - pair.World.Z, 2));
            items.Add(new ControlPointCheck(pair.Label ?? $"P{index + 1}", deviation, expected, pair.World));
        }
        var max = items.Count == 0 ? 0 : items.Max(item => item.Deviation);
        var status = items.Count == 0 ? "unverified" : max <= tolerance ? "pass" : "fail";
        return new ControlPointReport(ContractVersion, tolerance, items.Count, max, status, items);
    }

    internal static void RequireFinite(ScenePoint point, string name)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
            throw new ArgumentException($"{name} 必须是有限数值。");
    }
}

public readonly record struct ScenePoint(double X, double Y, double Z)
{
    public static ScenePoint Origin => new(0, 0, 0);
}

public readonly record struct SceneQuaternion(double X, double Y, double Z, double W);

public sealed record SceneCrs(int Contract, string Unit, string Up, string Handedness, string YawUnit,
    string CadUnit, double CadScale, bool CadFlipY, double RotationDeg, ScenePoint Offset, double FloorElevation);

public sealed record ControlPointPair(string? Label, ScenePoint Cad, ScenePoint World);

public sealed record ControlPointCheck(string Label, double Deviation, ScenePoint Expected, ScenePoint Actual);

public sealed record ControlPointReport(int Contract, double Tolerance, int Checked, double MaxDeviation,
    string Status, IReadOnlyList<ControlPointCheck> Items);
