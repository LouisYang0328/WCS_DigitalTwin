"""DXF 图纸 → SceneDocument V1（P2 流水线编排）。

流水线（每一步都有独立报告，失败不吞）：

    precheck（调用方已跑）→ 解析 → 块展开/嵌套变换 → 清洗 → 分类 → 编号匹配 → 质量清单

设计原则：
* 只输出"能解释来源"的对象：每个对象都带命中的规则 ID、原始图层/句柄/块链；
* 缺编号、缺高度、未知设备不丢弃，而是降级并进 `quality.items`；
* 质量清单有 error 时 `blocking=True`，调用方不得把结果当成完整成功。

坐标：CAD 平面 (x, y) → 世界 (x, -y)，单位按 $INSUNITS 折算成米，楼层标高只加一次。
"""

from __future__ import annotations

import re

import mapping
import quality
from cleanup import clean
from dxf_flatten import coverage, flatten
from dxf_reader import entity_bounds, unit_scale

PROJECT_PATTERN = re.compile(r"^[a-z0-9][a-z0-9-]{1,31}$")
TEXT_NUMBER = re.compile(r"^\d{4}$")
CRANE_BLOCK = re.compile(r"^TC\d{1,3}$", re.IGNORECASE)

TEMPLATES = {
    "conveyor": ("conveyor", "1.0.0"),
    "rack": ("rack", "1.0.0"),
    "crane": ("crane", "1.0.0"),
    "placeholder": ("placeholder", "1.0.0"),
}
ASSUMED_HEIGHT = {"conveyor": 0.64, "rack": 10.0, "crane": 20.0, "placeholder": 1.0}
CRANE_SIZE = {"width": 1.8, "length": 40.0}


class SceneBuildError(Exception):
    """图纸事实不足以生成场景（无实体、无编号、无可识别轮廓）。"""


def build_scene(parsed: dict, options: dict) -> dict:
    options = options or {}
    project = str(options.get("project") or "").strip().lower()
    if not PROJECT_PATTERN.match(project):
        raise SceneBuildError(f"项目编码不合法：{options.get('project')}")
    scene_id = str(options.get("sceneId") or "cad-import")
    version = str(options.get("version") or "draft-1")
    floors = options.get("floors") or [{"level": 1, "name": "一层", "elevation": 0}]
    floor = floors[0]
    floor_level = int(floor.get("level", 1))
    elevation = float(floor.get("elevation") or 0)

    scale, unit_name, unit_assumed = unit_scale(parsed.get("insunits"))
    warnings: list[str] = []
    if unit_assumed:
        warnings.append("图纸未标注 $INSUNITS，按毫米处理；请确认单位后重新导入")
    if len(floors) > 1:
        warnings.append(f"本次导入只处理第一层（{floor_level}F），多楼层需按层拆分图纸")

    flattened, flatten_report = flatten(parsed, options.get("flatten") or {})
    if flatten_report["droppedZ"]:
        warnings.append(f"{flatten_report['droppedZ']} 个块的外参不是 ±Z，平面场景已忽略 Z 分量")
    if not flattened:
        raise SceneBuildError("图纸中没有可识别的轮廓（支持 LINE/LWPOLYLINE/POLYLINE/CIRCLE/ARC/INSERT）")
    cleaned, cleanup_report = clean(flattened, options.get("cleanup") or {})

    texts = [entity for entity in cleaned
             if entity["type"] in ("TEXT", "MTEXT", "ATTRIB")
             and TEXT_NUMBER.match((entity.get("text") or "").strip())]

    objects: list[dict] = []
    classified = {"conveyor": 0, "rack": 0, "crane": 0, "placeholder": 0}
    skipped_non_device = 0
    used_sources: dict[str, int] = {}

    for entity in cleaned:
        if entity["type"] in ("TEXT", "MTEXT", "ATTRIB"):
            continue
        kind, rule = mapping.classify(entity)
        geometry = mapping.geometry_summary(entity, scale, options.get("mapping") or {})
        if kind is None:
            if not mapping.is_device_contour(entity, geometry):
                skipped_non_device += 1
                continue
            kind, rule = "placeholder", "R5"

        issues: list[dict] = []
        source = _source_of(entity, geometry, texts)
        if source is None:
            block = (entity.get("blockName") or "").upper()
            if kind == "crane" and CRANE_BLOCK.match(block):
                # 块名就是图纸上的设备编号，优先于句柄。
                source = _sanitize(block)
            else:
                source = _sanitize(entity.get("sourceHandle") or entity.get("handle") or f"X{len(objects) + 1}")
                issues.append({"code": "MISSING_NUMBER"})
        if kind == "placeholder":
            issues.append({"code": "PLACEHOLDER",
                           "message": f"图层 {entity.get('layer')} 的闭合轮廓未命中分类规则，按占位处理"})

        used_sources[source] = used_sources.get(source, 0) + 1
        if used_sources[source] > 1:
            issues.append({"code": "DUPLICATE_NUMBER",
                           "message": f"设备编号 {source} 在图纸中出现多次，需要人工确认"})
            source = f"{source}-DUP{used_sources[source]}"

        template_id, template_version = TEMPLATES[kind]
        if kind == "crane":
            width = CRANE_SIZE["width"]
            depth = CRANE_SIZE["length"]
            height = ASSUMED_HEIGHT["crane"]
            assumed = ["height", "length"]
        else:
            width = geometry["width"]
            depth = geometry["depth"]
            height = ASSUMED_HEIGHT[kind]
            assumed = list(dict.fromkeys(["height", *geometry.get("assumed", [])]))

        # 跨层设备（堆垛机）身份不带楼层：同一台机构在 1F/2F 都可见，但只实例化一次。
        object_floor = "*" if kind == "crane" else str(floor_level)
        objects.append({
            "id": f"{project}:{object_floor}:{kind}:{source}",
            "kind": kind,
            "floor": object_floor,
            "templateId": template_id,
            "templateVersion": template_version,
            "position": {
                "x": round(geometry["center"][0] * scale, 4),
                "y": round(elevation, 4),
                "z": round(-geometry["center"][1] * scale, 4),
            },
            "yawDeg": round(geometry["yawDeg"], 3),
            "size": {"width": round(width, 4), "length": round(depth, 4), "height": height},
            "params": {
                "layer": entity.get("layer"),
                "entity": entity["type"],
                "rule": rule,
                "axis": geometry["axis"],
                "block": entity.get("blockName") or None,
                **({"spansFloors": [floor_level]} if kind == "crane" else {}),
            },
            "source": {
                "drawingNo": source,
                "handle": entity.get("sourceHandle") or entity.get("handle") or None,
                "entity": entity["type"],
                "layer": entity.get("sourceLayer") or entity.get("layer"),
            },
            "assumed": assumed,
            "_issues": issues,
        })
        classified[kind] = classified.get(kind, 0) + 1

    if not objects:
        raise SceneBuildError("图纸中没有可识别的设备轮廓；请检查图层命名或补充编号")

    coverage_report = coverage(parsed, flattened, flatten_report)
    coverage_report["skippedNonDevice"] = skipped_non_device
    if parsed.get("unknown"):
        detail = "、".join(f"{name}×{count}" for name, count in sorted(parsed["unknown"].items()))
        warnings.append(f"未支持实体 {detail}，未参与建模；需人工确认是否关键")
    for missing in flatten_report["missingBlocks"]:
        warnings.append(f"缺失块定义 {missing}，已按占位保留")
    if flatten_report["cycles"]:
        warnings.append(f"块循环引用已跳过：{'、'.join(flatten_report['cycles'])}")
    if cleanup_report["removed"]["duplicates"]:
        warnings.append(f"清洗移除重复几何 {cleanup_report['removed']['duplicates']} 条")
    if cleanup_report["removed"]["frames"]:
        warnings.append(f"清洗移除图框轮廓 {cleanup_report['removed']['frames']} 个")
    if cleanup_report["openContours"]:
        warnings.append(f"{len(cleanup_report['openContours'])} 条轮廓未闭合，可能影响设备识别")

    quality_report = quality.report(objects, {
        "precheck": options.get("precheck"),
        "coverage": coverage_report,
        "cleanup": cleanup_report,
    })
    missing_numbers = [item for item in quality_report["items"] if item["code"] == "Q_MISSING_NUMBER"]
    if missing_numbers:
        warnings.append(f"{len(missing_numbers)} 个设备缺少编号文字，来源编号暂用 DXF 句柄；需人工补录")

    for obj in objects:
        obj.pop("_issues", None)
    objects.sort(key=lambda item: item["id"])

    return {
        "schemaVersion": 1,
        "projectCode": project,
        "sceneId": scene_id,
        "version": version,
        "status": "draft",
        "source": {
            "assetId": options.get("assetId"),
            "kind": "dxf",
            "hash": options.get("hash"),
            "note": f"由 {unit_name} 图纸解析，比例 {scale} m/单位",
        },
        "coordinates": {
            "unit": "m",
            "up": "Y",
            "handedness": "right",
            "yawUnit": "deg-ccw",
            "cadUnit": "plan",
            "cadScale": scale,
            "cadFlipY": True,
            "rotationDeg": 0,
            "offset": {"x": 0, "y": 0, "z": 0},
            "projection": "linear",
        },
        "floors": [
            {"level": int(item.get("level", 1)), "name": str(item.get("name", f"L{item.get('level', 1)}")),
             "elevation": float(item.get("elevation") or 0)}
            for item in floors
        ],
        "objects": objects,
        "warnings": warnings,
        "classification": classified,
        "coverage": coverage_report,
        "cleanup": cleanup_report,
        "quality": quality_report,
    }


def _source_of(entity: dict, geometry: dict, texts: list[dict]):
    """在设备短边范围内找编号文字；距离近的优先，避免大轮廓吸走邻居编号。"""
    center = geometry["center"]
    tolerance = max(min(geometry["width"], geometry["depth"]), 0.1) / 0.001
    best, best_distance = None, None
    for text in texts:
        bounds = entity_bounds(text)
        if not bounds:
            continue
        point = ((bounds[0] + bounds[2]) / 2, (bounds[1] + bounds[3]) / 2)
        distance = ((center[0] - point[0]) ** 2 + (center[1] - point[1]) ** 2) ** 0.5
        if distance > tolerance:
            continue
        if best_distance is None or distance < best_distance:
            best_distance, best = distance, text
    if best is None:
        return None
    return _sanitize(best.get("text") or "")


def _sanitize(value: str) -> str:
    text = re.sub(r"[^A-Za-z0-9._-]+", "-", (value or "").strip()).upper().strip("-.")
    if not text:
        text = "X"
    if not text[0].isalnum():
        text = "X" + text
    return text[:32]
