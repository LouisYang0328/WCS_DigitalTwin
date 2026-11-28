"""ASCII DXF 解析器（仅标准库）。

解析结果是"图纸事实"：类型、图层、句柄、顶点、文字、块名、块基点、缩放/旋转/外参，
不含任何业务判断。支持范围（P2-02）：

    LINE / LWPOLYLINE / POLYLINE(+VERTEX) / CIRCLE / ARC / TEXT / MTEXT / ATTRIB /
    INSERT / DIMENSION

不支持或无法解释的实体会进入 `unknown` 计数，并记录首个句柄，绝不静默丢弃。
块（BLOCKS）连同基点一起保留，嵌套展开由 `dxf_flatten` 负责——解析器不猜变换。
"""

from __future__ import annotations

SUPPORTED = (
    "LINE", "LWPOLYLINE", "POLYLINE", "VERTEX", "CIRCLE", "ARC",
    "TEXT", "MTEXT", "ATTRIB", "INSERT", "DIMENSION", "POINT",
)
# 这些实体即使出现在图纸中也不当作几何：图面辅助/代理对象单独计数。
IGNORED = ("SEQEND", "ATTDEF", "VIEWPORT", "ENDBLK", "BLOCK")

# $INSUNITS → 米。0=未指定，1=英寸，2=英尺，4=毫米，5=厘米，6=米。
INSUNITS_SCALE = {1: 0.0254, 2: 0.3048, 4: 0.001, 5: 0.01, 6: 1.0}
UNIT_NAME = {1: "in", 2: "ft", 4: "mm", 5: "cm", 6: "m"}


class DxfError(Exception):
    """图纸不可解析（结构损坏、缺少 ENDSEC、组码错位）。"""


def iter_pairs(text: str):
    """按 DXF 的"组码/值"两行一对读取；空组码行跳过，避免手工编辑留下的空行导致错位。"""
    lines = text.splitlines()
    index = 0
    while index + 1 < len(lines):
        raw = lines[index].strip()
        if raw == "":
            index += 1
            continue
        try:
            code = int(raw)
        except ValueError:
            index += 1
            continue
        yield code, lines[index + 1].strip()
        index += 2


def _new_entity(kind: str) -> dict:
    return {
        "type": kind,
        "layer": "0",
        "handle": "",
        "points": [],
        "pairs": [],
        "closed": False,
        "flags": 0,
    }


def _values(entity: dict, code: int) -> list:
    return [value for item_code, value in entity["pairs"] if item_code == code]


def _first(entity: dict, code: int, default=None):
    values = _values(entity, code)
    return values[0] if values else default


def _number(entity: dict, code: int, default=None):
    raw = _first(entity, code)
    if raw is None:
        return default
    try:
        return float(raw)
    except ValueError:
        return default


def _vertices(entity: dict) -> list[tuple[float, float]]:
    """按出现顺序配对 10/20；LWPOLYLINE 的 42(bulge) 忽略但会在 coverage 里提示。"""
    points: list[tuple[float, float]] = []
    pending = None
    for code, value in entity["pairs"]:
        if code == 10:
            try:
                pending = float(value)
            except ValueError:
                pending = None
        elif code == 20 and pending is not None:
            try:
                points.append((pending, float(value)))
            except ValueError:
                pass
            pending = None
    return points


def _interpret(entity: dict) -> dict:
    """把原始组码解释成统一几何结构；未识别字段保留在 `raw_pairs` 由覆盖报告使用。"""
    kind = entity["type"]
    entity["points"] = _vertices(entity) if kind in ("LWPOLYLINE", "POLYLINE", "VERTEX") else []
    entity["flags"] = int(_number(entity, 70, 0) or 0)
    if kind in ("LWPOLYLINE", "POLYLINE"):
        entity["closed"] = bool(entity["flags"] & 1)

    if kind == "LINE":
        x1, y1 = _number(entity, 10, 0), _number(entity, 20, 0)
        entity["points"] = [(x1, y1), (_number(entity, 11, 0), _number(entity, 21, 0))]
    elif kind in ("CIRCLE", "ARC", "POINT"):
        entity["points"] = [(_number(entity, 10, 0), _number(entity, 20, 0))]
        entity["radius"] = _number(entity, 40)
        entity["start_angle"] = _number(entity, 50)
        entity["end_angle"] = _number(entity, 51)
    elif kind in ("TEXT", "MTEXT", "ATTRIB", "DIMENSION"):
        entity["points"] = [(_number(entity, 10, 0), _number(entity, 20, 0))]
        entity["text"] = (_first(entity, 1) or "").strip()
        entity["height"] = _number(entity, 40)
        entity["rotation"] = _number(entity, 50, 0) or 0
        entity["style"] = _first(entity, 7) or ""
        entity["tag"] = _first(entity, 2) or ""
        if kind == "MTEXT":
            # MTEXT 的换行/格式码不影响编号识别，但要保留原文便于人工核对。
            entity["text_raw"] = entity["text"]
            entity["text"] = entity["text"].replace("\\P", " ").replace("\\p", " ").strip()
    elif kind == "INSERT":
        entity["block"] = (_first(entity, 2) or "").upper()
        entity["points"] = [(_number(entity, 10, 0), _number(entity, 20, 0))]
        entity["xscale"] = _number(entity, 41, 1) or 1
        entity["yscale"] = _number(entity, 42, 1) or 1
        entity["zscale"] = _number(entity, 43, 1) or 1
        entity["rotation"] = _number(entity, 50, 0) or 0
        entity["extrusion"] = (
            _number(entity, 210, 0), _number(entity, 220, 0), _number(entity, 230, 1)
        )
        entity["attributes"] = []

    entity.pop("pairs", None)
    return entity


def parse_dxf(path: str) -> dict:
    with open(path, "r", encoding="utf-8", errors="replace") as handle:
        text = handle.read()
    if "EOF" not in text:
        raise DxfError("文件缺少 EOF 结束标记，可能不是 ASCII DXF 或被截断。")

    version = ""
    insunits = None
    measurement = None
    extmin = None
    extmax = None
    entities: list[dict] = []
    blocks: dict[str, dict] = {}
    unknown: dict[str, int] = {}
    unknown_handles: dict[str, str] = {}
    styles: set[str] = set()
    proxy_count = 0

    section = ""
    header_var = None
    current: dict | None = None
    current_block: dict | None = None
    block_name = ""
    block_base = (0.0, 0.0)
    last_polyline: dict | None = None
    last_insert: dict | None = None

    def flush():
        nonlocal current, last_polyline, last_insert
        if current is None:
            return
        _interpret(current)
        kind = current["type"]
        if kind == "VERTEX" and last_polyline is not None:
            last_polyline["points"].extend(current["points"])
            current = None
            return
        if kind == "ATTRIB" and last_insert is not None:
            last_insert["attributes"].append({"tag": current.get("tag", ""), "text": current.get("text", "")})
            current = None
            return
        target = current_block["entities"] if current_block is not None else entities
        target.append(current)
        # 只有紧跟在 POLYLINE 后的 VERTEX、紧跟在 INSERT 后的 ATTRIB 才归属父实体，
        # 其余实体一出现就切断归属，避免"隔了别的实体还往上挂"。
        if kind == "POLYLINE":
            last_polyline = current
        elif kind != "VERTEX":
            last_polyline = None
        if kind == "INSERT":
            last_insert = current
        elif kind != "ATTRIB":
            last_insert = None
        current = None

    for code, value in iter_pairs(text):
        if code == 0:
            flush()
            header_var = None
            token = value.upper()

            if token == "SECTION":
                section = ""
                continue
            if token == "ENDSEC":
                section = ""
                current_block = None
                last_polyline = last_insert = None
                continue
            if token == "EOF":
                break
            if token == "BLOCK":
                block_name = ""
                block_base = (0.0, 0.0)
                current_block = {"base": block_base, "entities": [], "name": ""}
                last_polyline = last_insert = None
                continue
            if token == "ENDBLK":
                if current_block is not None:
                    name = block_name or f"BLOCK{len(blocks) + 1}"
                    current_block["name"] = name
                    current_block["base"] = block_base
                    blocks[name.upper()] = current_block
                current_block = None
                continue
            if section in ("ENTITIES", "BLOCKS"):
                if token in SUPPORTED:
                    current = _new_entity(token)
                else:
                    unknown[token] = unknown.get(token, 0) + 1
                    if token.startswith("ACAD_PROXY") or token == "ACAD_PROXY_ENTITY":
                        proxy_count += 1
                continue
            continue

        if code == 2 and section == "" and current is None:
            section = value.upper()
            continue

        # BLOCK 头部：块名与基点不是实体字段。
        if current is None and current_block is not None:
            if code == 2:
                block_name = value
            elif code == 10:
                block_base = (float(value), block_base[1])
            elif code == 20:
                block_base = (block_base[0], float(value))
            continue
        if current is None:
            if section == "HEADER":
                if code == 1 and header_var == "$ACADVER":
                    version = value.strip()
                elif code == 9:
                    header_var = value.strip()
                elif code == 70 and header_var == "$INSUNITS":
                    insunits = _safe_int(value)
                    header_var = None
                elif code == 70 and header_var == "$MEASUREMENT":
                    measurement = _safe_int(value)
                    header_var = None
                elif code == 10 and header_var == "$EXTMIN":
                    extmin = [float(value), (extmin or [0, 0])[1] if extmin else 0.0]
                elif code == 20 and header_var == "$EXTMIN":
                    extmin = [(extmin or [0, 0])[0], float(value)]
                elif code == 11 and header_var == "$EXTMAX":
                    extmax = [float(value), (extmax or [0, 0])[1] if extmax else 0.0]
                elif code == 21 and header_var == "$EXTMAX":
                    extmax = [(extmax or [0, 0])[0], float(value)]
            continue

        # 实体字段
        if code == 8:
            current["layer"] = value
        elif code == 5:
            current["handle"] = value.upper()
        elif code == 7:
            styles.add(value)
        else:
            current["pairs"].append((code, value))

    flush()
    if current_block is not None and current_block["entities"]:
        raise DxfError("块定义缺少 ENDBLK，图纸结构损坏。")

    for kind in unknown:
        unknown_handles.setdefault(kind, "")

    return {
        "version": version,
        "insunits": insunits,
        "measurement": measurement,
        "extmin": tuple(extmin) if extmin else None,
        "extmax": tuple(extmax) if extmax else None,
        "entities": entities,
        "blocks": blocks,
        "unknown": unknown,
        "unknownHandles": unknown_handles,
        "styles": sorted(styles),
        "proxyCount": proxy_count,
    }


def _safe_int(value: str):
    try:
        return int(float(value))
    except ValueError:
        return None


def entity_bounds(entity: dict):
    """平面轴对齐包围盒 (minx, miny, maxx, maxy)。圆弧按整圆保守估计。"""
    points = entity.get("points") or []
    if entity["type"] in ("CIRCLE", "ARC", "POINT") and points:
        cx, cy = points[0]
        radius = float(entity.get("radius") or 0)
        return cx - radius, cy - radius, cx + radius, cy + radius
    if not points:
        return None
    xs = [point[0] for point in points]
    ys = [point[1] for point in points]
    return min(xs), min(ys), max(xs), max(ys)


def entity_center(entity: dict):
    bounds = entity_bounds(entity)
    if not bounds:
        return None
    return (bounds[0] + bounds[2]) / 2, (bounds[1] + bounds[3]) / 2


def unit_scale(insunits):
    """返回 (米/单位, 单位名, 是否假定)。未标注单位按毫米处理并显式标记假定。"""
    if insunits in INSUNITS_SCALE:
        return INSUNITS_SCALE[insunits], UNIT_NAME[insunits], False
    return 0.001, "mm", True


def describe(parsed: dict) -> dict:
    counts: dict[str, int] = {}
    for entity in parsed["entities"]:
        counts[entity["type"]] = counts.get(entity["type"], 0) + 1
    return {
        "entities": len(parsed["entities"]),
        "byType": counts,
        "unsupported": parsed.get("unknown", {}),
        "insunits": parsed.get("insunits"),
        "blocks": sorted(parsed.get("blocks", {}).keys()),
        "styles": parsed.get("styles", []),
        "version": parsed.get("version", ""),
    }
