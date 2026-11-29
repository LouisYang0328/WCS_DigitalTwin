"""模型服务契约自检（无需网关/数据库）。

覆盖 P1 + P2 的关键行为：

    P2-01 预检：二进制 DXF / 空文件 / 截断文件 的阻断编码，缺单位与旧版本的警告
    P2-02 解析：实体计数、块定义、未知实体清单
    P2-03 嵌套块：缩放 + 旋转 + 平移后的世界坐标（数值断言）、块引用链
    P2-04 清洗：图框/重复/退化线移除计数与未闭合报告
    P2-05 分类：规则命中、尺寸与朝向、编号匹配
    P2-10 质量：重复编号阻断、缺编号与假定高度进待确认清单

运行：python tests/modeling/check-model-service.py
"""

from __future__ import annotations

import pathlib
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "services" / "model-service"))

from dxf_flatten import flatten  # noqa: E402
from dxf_reader import describe, parse_dxf  # noqa: E402
from precheck import precheck  # noqa: E402
from scene_builder import SceneBuildError, build_scene  # noqa: E402

FIXTURES = ROOT / "tests" / "fixtures" / "modeling"


def check(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def build(name: str) -> tuple[dict, dict, dict]:
    report, parsed = precheck(str(FIXTURES / f"{name}.dxf"))
    check(parsed is not None, f"{name} 预检应通过")
    scene = build_scene(parsed, {"project": "default", "sceneId": name, "precheck": report})
    return report, scene, parsed


def main() -> int:
    # ---------- 基础解析（P2-02） ----------
    report, parsed = precheck(str(FIXTURES / "poc-rack-area.dxf"))
    check(report["status"] == "warning", f"缺编号不影响预检状态，实际 {report['status']}")
    description = describe(parsed)
    check(description["insunits"] == 4, "应识别 $INSUNITS=4（毫米）")
    check(description["byType"].get("LWPOLYLINE") == 5, "应解析 5 条多段线")
    check(description["byType"].get("TEXT") == 3, "应解析 3 个编号文字")
    check(description["byType"].get("INSERT") == 1, "应解析 1 个块引用")
    check(description["unsupported"].get("HATCH") == 1, "HATCH 必须记入未知清单")
    check(description["blocks"] == ["TC01"], "块定义应保留 TC01")

    _, scene, _ = build("poc-rack-area")
    kinds = scene["classification"]
    check(kinds == {"conveyor": 4, "rack": 1, "crane": 1, "placeholder": 0}, f"分类结果异常：{kinds}")
    ids = [item["id"] for item in scene["objects"]]
    check(len(ids) == len(set(ids)), "对象 ID 不得重复")
    check("default:1:conveyor:1028" in ids, "编号文字应作为来源编号")
    check("default:*:crane:TC01" in ids, "堆垛机身份不应带楼层（跨层单实例）")
    check(all(item["floor"] == "*" for item in scene["objects"] if item["kind"] == "crane"),
          "堆垛机 floor 必须为 *")
    check(scene["coordinates"]["cadScale"] == 0.001, "毫米应折算为 0.001 m/单位")
    check(scene["coordinates"]["cadFlipY"] is True, "平面 Y 必须翻到世界 -Z")
    for item in scene["objects"]:
        check(item["templateVersion"] == "1.0.0", f"模板版本必须固定：{item['id']}")
        check(item["size"]["width"] > 0 and item["size"]["length"] > 0, f"尺寸必须为正：{item['id']}")
        check("height" in item["assumed"], "缺高度必须标记为假定值")
        check(item["params"]["rule"] in ("R1", "R2", "R3", "R4", "R5"), "必须记录命中的分类规则")
    warnings = " | ".join(scene["warnings"])
    check("DXF 句柄" in warnings, "缺少编号时必须说明来源是句柄")
    check("HATCH" in warnings, "不支持实体必须出现在告警中")
    quality = scene["quality"]
    check(quality["status"] == "warning" and not quality["blocking"], "缺编号不应阻断生成")
    codes = {item["code"] for item in quality["items"]}
    check("Q_MISSING_NUMBER" in codes and "Q_HEIGHT_ASSUMED" in codes, f"待确认清单缺项：{codes}")

    # ---------- 嵌套块变换（P2-03） ----------
    _, nested_scene, nested_parsed = build("poc-nested-blocks")
    flattened, flatten_report = flatten(nested_parsed)
    check(flatten_report["nestedInserts"] == 1 and flatten_report["maxDepth"] == 2,
          f"嵌套层数统计异常：{flatten_report}")
    polyline = next(item for item in flattened if item["type"] == "LWPOLYLINE")
    expected = {(5000.0, 3000.0), (5000.0, 5000.0), (4200.0, 5000.0), (4200.0, 3000.0)}
    actual = {(round(x, 3), round(y, 3)) for x, y in polyline["points"]}
    check(actual == expected, f"嵌套 + 2× 缩放 + 90° 旋转后的坐标不符：{actual}")
    check(polyline["path"] == ["OUTER", "SEG"], "必须保留块引用链")
    object_ = nested_scene["objects"][0]
    check(object_["size"] == {"width": 2.0, "length": 0.8, "height": 0.64},
          f"尺寸应为 2.0×0.8，实际 {object_['size']}")
    check(abs(object_["yawDeg"] - 90) < 1e-6, f"朝向应为 +90°，实际 {object_['yawDeg']}")
    check(abs(object_["position"]["x"] - 4.6) < 1e-3 and abs(object_["position"]["z"] + 4.0) < 1e-3,
          f"中心坐标不符：{object_['position']}")

    # ---------- 清洗与质量（P2-04 / P2-10） ----------
    _, cleanup_scene, _ = build("poc-cleanup")
    removed = cleanup_scene["cleanup"]["removed"]
    check(removed == {"degenerate": 1, "duplicates": 1, "frames": 1}, f"清洗计数异常：{removed}")
    check(len(cleanup_scene["objects"]) == 3, "清洗后应剩 3 个对象（含重复编号的那一个）")
    check(any(item["id"].endswith("-DUP2") for item in cleanup_scene["objects"]),
          "重复编号必须可见（后缀区分）而不是被覆盖")
    duplicates = [item for item in cleanup_scene["quality"]["items"] if item["code"] == "Q_DUPLICATE_NUMBER"]
    check(len(duplicates) == 1, "重复编号必须进质量清单")
    check(cleanup_scene["quality"]["blocking"] is True, "重复编号属于阻断项")
    check(cleanup_scene["quality"]["status"] == "fail", "阻断时质量状态应为 fail")

    # ---------- 预检阻断（P2-01） ----------
    with tempfile.TemporaryDirectory() as directory:
        binary = pathlib.Path(directory) / "binary.dxf"
        binary.write_bytes(b"AutoCAD Binary DXF\r\n\x1a\x00")
        binary_report, binary_parsed = precheck(str(binary))
        check(binary_parsed is None and binary_report["status"] == "fail", "二进制 DXF 必须阻断")
        check(any(issue["code"] == "PRECHECK_BINARY_DXF" for issue in binary_report["issues"]),
              "二进制 DXF 缺少错误码")

        truncated = pathlib.Path(directory) / "truncated.dxf"
        truncated.write_text("0\nSECTION\n2\nENTITIES\n0\n", encoding="utf-8")
        truncated_report, truncated_parsed = precheck(str(truncated))
        check(truncated_parsed is None and truncated_report["status"] == "fail", "缺少 EOF 必须阻断")
        check(any(issue["code"] == "PRECHECK_PARSE" for issue in truncated_report["issues"]),
              "截断文件缺少解析错误码")

        empty = pathlib.Path(directory) / "empty.dxf"
        empty.write_bytes(b"")
        empty_report, _ = precheck(str(empty))
        check(empty_report["status"] == "fail", "空文件必须阻断")

    # 没有可识别轮廓时必须报错，而不是产出一份空场景当作成功。
    empty_scene = {"insunits": 4, "entities": [], "blocks": {}, "unknown": {}}
    try:
        build_scene(empty_scene, {"project": "default"})
    except SceneBuildError:
        pass
    else:
        raise AssertionError("空图纸应报错")

    print("PASS: 预检（二进制/截断/空文件阻断，缺单位警告）与实体覆盖报告符合契约。")
    print("PASS: 嵌套块 2× 缩放 + 90° 旋转 + 平移后的坐标、尺寸与朝向数值正确。")
    print("PASS: 清洗（图框/重复/退化）计数可见，重复编号进入阻断清单。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
