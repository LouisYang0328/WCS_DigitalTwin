"""分类规则 V1（P2-05）。

规则按优先级执行，命中即停止，并把命中的规则 ID 写进对象，便于现场解释"为什么它是货架"：

    R1 块名 ^TC\\d{1,3}$            → 堆垛机（跨层）
    R2 图层含 RACK/SHELF/货架        → 货架
    R3 图层含 CONV/CV/ROLLER/输送     → 输送段
    R4 图层含 CRANE/堆垛机           → 堆垛机
    R5 闭合轮廓 + 足够面积            → 占位（未知设备，保留可见、待人工补录）

几何提取：尺寸取主导边与次导边（不是包围盒，避免旋转矩形被算大），
朝向取主导边角度并按"CAD 角度 → 世界 yaw"换算（平面 Y 翻到 −Z 后角度取反）。
"""

from __future__ import annotations

import math
import re

CRANE_BLOCK = re.compile(r"^TC\d{1,3}$", re.IGNORECASE)
RACK_LAYER = re.compile(r"RACK|SHELF|货架", re.IGNORECASE)
CONVEYOR_LAYER = re.compile(r"CONV|CV|ROLLER|输送", re.IGNORECASE)
CRANE_LAYER = re.compile(r"CRANE|STACKER|堆垛", re.IGNORECASE)

RULES = (
    {"id": "R1", "kind": "crane", "when": "block-name"},
    {"id": "R2", "kind": "rack", "when": "layer"},
    {"id": "R3", "kind": "conveyor", "when": "layer"},
    {"id": "R4", "kind": "crane", "when": "layer"},
    {"id": "R5", "kind": "placeholder", "when": "closed-contour"},
)

# 关闭轮廓的最小面积（米²）：碎片线框不当作设备，只留在覆盖报告里。
MIN_PLACEHOLDER_AREA = 0.25


def classify(entity: dict) -> tuple[str | None, str | None]:
    layer = entity.get("layer") or ""
    # 展开后的块内实体不再带 INSERT 的 block 字段，用块链末端识别"来自哪个块"。
    block = (entity.get("block") or entity.get("blockName") or "").upper()
    if CRANE_BLOCK.match(block):
        return "crane", "R1"
    if RACK_LAYER.search(layer):
        return "rack", "R2"
    if CONVEYOR_LAYER.search(layer):
        return "conveyor", "R3"
    if CRANE_LAYER.search(layer):
        return "crane", "R4"
    return None, None


def geometry_summary(entity: dict, scale: float, options: dict | None = None) -> dict:
    """提取中心、长/短边（米）与朝向（世界 yaw，度）。"""
    settings = options or {}
    points = entity.get("points") or []
    default_width = float(settings.get("defaultWidth") or 0.6)

    if entity["type"] in ("CIRCLE", "ARC"):
        center = points[0] if points else (0.0, 0.0)
        diameter = float(entity.get("radius") or 0) * 2 * scale
        return {"center": center, "width": diameter, "depth": diameter,
                "yawDeg": 0.0, "axis": "x", "assumed": ["width", "depth"]}

    if entity["type"] == "LINE" and len(points) >= 2:
        (x1, y1), (x2, y2) = points[0], points[1]
        length = math.dist((x1, y1), (x2, y2)) * scale
        angle = _normalize(_angle_of(x2 - x1, y2 - y1))
        return {"center": ((x1 + x2) / 2, (y1 + y2) / 2), "width": max(length, 0.05),
                "depth": default_width, "yawDeg": angle, "axis": "x",
                "assumed": ["depth"]}

    if len(points) >= 2:
        xs = [point[0] for point in points]
        ys = [point[1] for point in points]
        center = ((min(xs) + max(xs)) / 2, (min(ys) + max(ys)) / 2)
        longest, second = _edges(points)
        if longest is None:
            return {"center": center, "width": 0.05, "depth": 0.05, "yawDeg": 0.0,
                    "axis": "x", "assumed": ["width", "depth"]}
        length, angle = longest
        width = second[0] if second else 0.0
        axis = "x" if abs(_normalize(angle)) < 45 else "z"
        # CAD 角度 → 世界 yaw 同号：平面 +Y 翻到世界 −Z 后，逆时针方向仍为逆时针。
        return {"center": center, "width": max(length * scale, 0.05),
                "depth": max(width * scale, 0.05) if width else default_width,
                "yawDeg": _normalize(angle), "axis": axis,
                "assumed": [] if width else ["depth"]}

    return {"center": (0.0, 0.0), "width": 0.05, "depth": 0.05, "yawDeg": 0.0,
            "axis": "x", "assumed": ["width", "depth"]}


def is_device_contour(entity: dict, geometry: dict) -> bool:
    if entity["type"] not in ("LWPOLYLINE", "POLYLINE", "CIRCLE", "ARC"):
        return False
    if not entity.get("closed") and entity["type"] in ("LWPOLYLINE", "POLYLINE"):
        return False
    return (geometry["width"] * geometry["depth"]) >= MIN_PLACEHOLDER_AREA


def _edges(points: list[tuple[float, float]]) -> tuple[tuple[float, float] | None, tuple | None]:
    """返回 (最长边, 与最长边不平行的次长边)。

    闭合矩形有四条边、其中两条与最长边平行；不排除平行边会把短边读成长边，
    让 1600×600 的输送段变成 1600×1600。这里用"角度差 > 30°"筛选次长边。
    """
    edges = []
    count = len(points)
    limit = count if count > 2 else count - 1
    for index in range(limit):
        start, end = points[index], points[(index + 1) % count]
        length = math.dist(start, end)
        edges.append((length, _angle_of(end[0] - start[0], end[1] - start[1])))
    if not edges:
        return None, None
    edges.sort(reverse=True)
    longest = edges[0]
    for candidate in edges[1:]:
        if abs(_normalize(candidate[1] - longest[1])) > 30:
            return longest, candidate
    return longest, None


def _angle_of(dx: float, dy: float) -> float:
    return math.degrees(math.atan2(dy, dx))


def _normalize(angle: float) -> float:
    """归一到 (-90, 90]：平面里的方向只关心轴，不关心正反。"""
    value = angle % 180
    if value > 90:
        value -= 180
    return value
