"""块展开与嵌套变换（P2-03）。

把 `parse_dxf` 的块定义展开成世界坐标下的平面实体，并保留：

* `path`：块引用链（如 `["TC01", "OUTER"]`），用于来源追溯与"同一块多次引用"识别；
* `matrix`：该实体最终的世界变换，便于数值回归；
* `sourceHandle` / `sourceLayer`：块内原始句柄与图层（图层 0 按 DXF 规则继承插入图层）。

限制与显式告警：
* 嵌套深度上限（默认 8）与块名循环引用一律拒绝并计数，不静默截断；
* 外参非 ±Z 时按任意轴算法换基，但平面场景会丢弃 Z 分量，报告中逐条标记；
* 未知/缺失的块定义保留 INSERT 本身为占位，不产出一堆"凭空出现"的几何。
"""

from __future__ import annotations

from dxf_geometry import apply, compose, insert_matrix, rotate, scale_factor, rotation_of

MAX_DEPTH = 8


def flatten(parsed: dict, options: dict | None = None) -> tuple[list[dict], dict]:
    settings = options or {}
    max_depth = int(settings.get("maxDepth") or MAX_DEPTH)
    blocks = parsed.get("blocks") or {}
    report = {
        "inserts": 0,
        "nestedInserts": 0,
        "maxDepth": 0,
        "missingBlocks": [],
        "cycles": [],
        "depthExceeded": [],
        "droppedZ": 0,
        "layerInherited": 0,
        "entitiesOut": 0,
    }
    flattened: list[dict] = []

    def emit(entity: dict, matrix, path: list[str], inherited_layer: str | None):
        item = dict(entity)
        item["points"] = [apply(matrix, point) for point in entity.get("points") or []]
        if "radius" in item and item["radius"] is not None:
            item["radius"] = float(item["radius"]) * scale_factor(matrix)
        if "rotation" in item and item["rotation"] is not None:
            item["rotation"] = float(item["rotation"]) + rotation_of(matrix)
        layer = item.get("layer") or "0"
        if layer == "0" and inherited_layer:
            layer = inherited_layer
            report["layerInherited"] += 1
        item["layer"] = layer
        item["sourceHandle"] = entity.get("handle", "")
        item["sourceLayer"] = entity.get("layer", "0")
        item["path"] = path
        item["blockName"] = path[-1] if path else ""
        item["matrix"] = matrix
        flattened.append(item)

    def walk(entities: list[dict], matrix, path: list[str], inherited_layer: str | None):
        for entity in entities:
            if entity["type"] != "INSERT":
                emit(entity, matrix, path, inherited_layer)
                continue

            report["inserts"] += 1
            if path:
                report["nestedInserts"] += 1
            block_name = (entity.get("block") or "").upper()
            block = blocks.get(block_name)
            if block is None:
                report["missingBlocks"].append(block_name or "(unnamed)")
                emit(entity, matrix, path + [block_name or "?"], inherited_layer)
                continue
            if block_name in path:
                report["cycles"].append("→".join(path + [block_name]))
                continue
            if len(path) + 1 > max_depth:
                report["depthExceeded"].append(block_name)
                continue

            local_matrix, dropped_z = insert_matrix(
                entity["points"][0] if entity.get("points") else (0.0, 0.0),
                block.get("base", (0.0, 0.0)),
                float(entity.get("xscale") or 1),
                float(entity.get("yscale") or 1),
                float(entity.get("rotation") or 0),
                entity.get("extrusion"),
            )
            if dropped_z:
                report["droppedZ"] += 1
            report["maxDepth"] = max(report["maxDepth"], len(path) + 1)
            walk(block["entities"], compose(matrix, local_matrix), path + [block_name], entity.get("layer"))
            # 块的属性文字（ATTRIB）等价于图纸上的标注文字，跟随块变换一起输出。
            for attribute in entity.get("attributes") or []:
                if not attribute.get("text"):
                    continue
                emit({
                    "type": "ATTRIB",
                    "layer": entity.get("layer", "0"),
                    "handle": "",
                    "points": [entity["points"][0] if entity.get("points") else (0.0, 0.0)],
                    "text": attribute.get("text", ""),
                    "tag": attribute.get("tag", ""),
                }, matrix, path + [block_name], entity.get("layer"))

    walk(parsed.get("entities") or [], (1.0, 0.0, 0.0, 1.0, 0.0, 0.0), [], None)
    report["entitiesOut"] = len(flattened)
    report["missingBlocks"] = sorted(set(report["missingBlocks"]))
    report["cycles"] = sorted(set(report["cycles"]))
    report["depthExceeded"] = sorted(set(report["depthExceeded"]))
    return flattened, report


def coverage(parsed: dict, flattened: list[dict], report: dict) -> dict:
    """实体覆盖报告：源类型计数、展开后计数、被跳过/未知清单。"""
    source_counts: dict[str, int] = {}
    for entity in parsed.get("entities") or []:
        source_counts[entity["type"]] = source_counts.get(entity["type"], 0) + 1
    flat_counts: dict[str, int] = {}
    for entity in flattened:
        flat_counts[entity["type"]] = flat_counts.get(entity["type"], 0) + 1
    skipped = []
    if report["missingBlocks"]:
        skipped.append({"reason": "missing-block", "items": report["missingBlocks"]})
    if report["cycles"]:
        skipped.append({"reason": "block-cycle", "items": report["cycles"]})
    if report["depthExceeded"]:
        skipped.append({"reason": "depth-exceeded", "items": report["depthExceeded"]})
    return {
        "source": source_counts,
        "flattened": flat_counts,
        "unknownEntities": parsed.get("unknown", {}),
        "skipped": skipped,
        "nestedInserts": report["nestedInserts"],
        "maxDepth": report["maxDepth"],
        "layerInherited": report["layerInherited"],
    }
