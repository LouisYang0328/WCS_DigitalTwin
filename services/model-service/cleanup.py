"""几何清洗（P2-04）。

清洗只做"与业务无关、可逆可审查"的动作，且每一步都记录数量：

    退化线（长度 ≤ 容差）→ 重复几何（同类型同坐标，容差内）→ 图框轮廓 → 未闭合轮廓报告

不做的事：把断线自动连成设备、按视觉猜测合并轮廓、删除"看起来重叠"的真实设备。
这些属于建模判断，必须由分类规则或人工确认完成，不能藏在清洗里。
"""

from __future__ import annotations

import math
import re

from dxf_reader import entity_bounds

FRAME_LAYER = re.compile(r"FRAME|BORDER|TITLE|图框|边框", re.IGNORECASE)
GEOMETRIC = ("LINE", "LWPOLYLINE", "POLYLINE", "CIRCLE", "ARC", "INSERT")


def clean(entities: list[dict], options: dict | None = None) -> tuple[list[dict], dict]:
    settings = options or {}
    tolerance = float(settings.get("tolerance") or 1.0)
    dedupe = settings.get("dedupe", True)
    remove_frames = settings.get("removeFrames", True)

    report = {
        "tolerance": tolerance,
        "before": len(entities),
        "after": 0,
        "removed": {"degenerate": 0, "duplicates": 0, "frames": 0},
        "removedHandles": {"degenerate": [], "duplicates": [], "frames": []},
        "openContours": [],
        "nearClosedContours": [],
    }

    kept: list[dict] = []
    for entity in entities:
        if entity["type"] not in GEOMETRIC:
            kept.append(entity)  # 文字/标注原样保留给分类阶段
            continue
        if _is_degenerate(entity, tolerance):
            report["removed"]["degenerate"] += 1
            report["removedHandles"]["degenerate"].append(entity.get("sourceHandle") or entity.get("handle"))
            continue
        kept.append(entity)

    if remove_frames:
        kept, dropped = _strip_frames(kept, tolerance)
        report["removed"]["frames"] += len(dropped)
        report["removedHandles"]["frames"] = dropped

    if dedupe:
        kept, dropped = _strip_duplicates(kept, tolerance)
        report["removed"]["duplicates"] += len(dropped)
        report["removedHandles"]["duplicates"] = dropped

    for entity in kept:
        if entity["type"] not in ("LWPOLYLINE", "POLYLINE") or entity.get("closed"):
            continue
        points = entity.get("points") or []
        if len(points) < 2:
            continue
        gap = math.dist(points[0], points[-1])
        entry = {
            "handle": entity.get("sourceHandle") or entity.get("handle"),
            "layer": entity.get("layer"),
            "gap": round(gap, 3),
        }
        if gap <= tolerance:
            report["nearClosedContours"].append(entry)
        else:
            report["openContours"].append(entry)

    report["after"] = len(kept)
    return kept, report


def _is_degenerate(entity: dict, tolerance: float) -> bool:
    if entity["type"] == "LINE":
        points = entity.get("points") or []
        return len(points) >= 2 and math.dist(points[0], points[1]) <= tolerance
    if entity["type"] in ("CIRCLE", "ARC"):
        return not entity.get("radius") or float(entity["radius"]) <= tolerance
    return False


def _strip_frames(entities: list[dict], tolerance: float) -> tuple[list[dict], list[str]]:
    """图框：图层像图框 + 闭合轮廓 + 面积覆盖全部几何的 80% 以上。"""
    candidates = []
    for index, entity in enumerate(entities):
        if entity["type"] not in ("LWPOLYLINE", "POLYLINE") or not entity.get("closed"):
            continue
        if not FRAME_LAYER.search(entity.get("layer") or ""):
            continue
        bounds = entity_bounds(entity)
        if bounds is None:
            continue
        area = max(bounds[2] - bounds[0], 0) * max(bounds[3] - bounds[1], 0)
        if area > 0:
            candidates.append((area, index, bounds))
    if not candidates:
        return entities, []

    candidates.sort(reverse=True)
    overall = _overall_bounds(entities)
    if overall is None:
        return entities, []
    overall_area = max(overall[2] - overall[0], tolerance) * max(overall[3] - overall[1], tolerance)
    frame_area, frame_index, frame_bounds = candidates[0]
    if frame_area < overall_area * 0.8:
        return entities, []
    inside = _covers(frame_bounds, overall, tolerance)
    if not inside:
        return entities, []
    handle = entities[frame_index].get("sourceHandle") or entities[frame_index].get("handle")
    return [item for i, item in enumerate(entities) if i != frame_index], [handle]


def _overall_bounds(entities: list[dict]):
    boxes = [entity_bounds(entity) for entity in entities]
    boxes = [box for box in boxes if box]
    if not boxes:
        return None
    return (min(box[0] for box in boxes), min(box[1] for box in boxes),
            max(box[2] for box in boxes), max(box[3] for box in boxes))


def _covers(outer, inner, tolerance: float) -> bool:
    return (outer[0] - tolerance <= inner[0] and outer[1] - tolerance <= inner[1] and
            outer[2] + tolerance >= inner[2] and outer[3] + tolerance >= inner[3])


def _strip_duplicates(entities: list[dict], tolerance: float) -> tuple[list[dict], list[str]]:
    seen: dict[str, str] = {}
    kept: list[dict] = []
    dropped: list[str] = []
    for entity in entities:
        if entity["type"] not in GEOMETRIC:
            kept.append(entity)
            continue
        signature = _signature(entity, tolerance)
        if signature is None:
            kept.append(entity)
            continue
        if signature in seen:
            dropped.append(entity.get("sourceHandle") or entity.get("handle") or "")
            continue
        seen[signature] = entity.get("sourceHandle") or ""
        kept.append(entity)
    return kept, dropped


def _signature(entity: dict, tolerance: float):
    """按容差取整的几何签名；文字/标注不参与去重（同编号重复是业务问题，要报告而不是删掉）。"""
    points = sorted(
        (round(point[0] / tolerance), round(point[1] / tolerance)) for point in (entity.get("points") or [])
    )
    if not points:
        return None
    return f"{entity['type']}:{entity.get('radius') and round(entity['radius'] / tolerance)}:{points}"
