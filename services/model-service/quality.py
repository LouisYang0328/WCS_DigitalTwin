"""质量与待确认清单（P2-10）。

把"解析、清洗、分类"过程中所有不敢替用户决定的事情集中成一张清单：

    单位未确认、高度/型号缺失、编号缺失或重复、文字与几何冲突、
    未知实体、缺失块、未闭合轮廓、占位对象

清单驱动导入页的"继续/补录/阻断"判断：`blocking=True` 时不能生成草稿，
只能退回修正；其余项允许继续，但必须随场景文档一起展示，不能折叠成一句"导入成功"。
"""

from __future__ import annotations

MAX_ITEMS_PER_CODE = 50


def _item(code: str, severity: str, message: str, object_id: str | None = None,
          suggestion: str = "") -> dict:
    return {"code": code, "severity": severity, "message": message,
            "objectId": object_id, "suggestion": suggestion}


def report(objects: list[dict], context: dict | None = None) -> dict:
    settings = context or {}
    items: list[dict] = []

    precheck = settings.get("precheck") or {}
    if precheck.get("status") == "fail":
        items.append(_item("Q_PARSE_BLOCKED", "error", "预检未通过，图纸不能生成草稿。", suggestion="按预检报告修复图纸"))
    for issue in precheck.get("issues") or []:
        if issue.get("code") in ("PRECHECK_UNITS_MISSING", "PRECHECK_UNITS_UNSUPPORTED", "PRECHECK_UNITS_MISMATCH"):
            items.append(_item("Q_UNIT_UNCONFIRMED", "warning",
                               issue.get("message", "单位未确认"), suggestion="导入时人工确认单位与比例"))
        if issue.get("code") == "PRECHECK_UNKNOWN_ENTITIES":
            items.append(_item("Q_UNSUPPORTED_ENTITIES", "info", issue.get("message", "存在未支持实体")))
        if issue.get("code") == "PRECHECK_PROXY_ENTITIES":
            items.append(_item("Q_PROXY_ENTITIES", "warning", issue.get("message", "存在代理对象")))

    coverage = settings.get("coverage") or {}
    for missing in (coverage.get("skipped") or []):
        if missing["reason"] == "missing-block":
            items.append(_item("Q_MISSING_BLOCK", "error",
                               f"缺失块定义：{'、'.join(missing['items'])}", suggestion="补齐块或仅保留占位"))
        elif missing["reason"] == "block-cycle":
            items.append(_item("Q_BLOCK_CYCLE", "warning",
                               f"块循环引用：{'、'.join(missing['items'])}"))
        elif missing["reason"] == "depth-exceeded":
            items.append(_item("Q_BLOCK_DEPTH", "warning",
                               f"块嵌套超过上限：{'、'.join(missing['items'])}"))

    cleanup = settings.get("cleanup") or {}
    if cleanup.get("removed", {}).get("duplicates"):
        items.append(_item("Q_DUPLICATE_GEOMETRY", "info",
                           f"清洗移除 {cleanup['removed']['duplicates']} 条重复几何"))
    if cleanup.get("removed", {}).get("frames"):
        items.append(_item("Q_FRAME_REMOVED", "info",
                           f"清洗移除图框轮廓 {cleanup['removed']['frames']} 个"))
    for contour in (cleanup.get("openContours") or [])[:MAX_ITEMS_PER_CODE]:
        items.append(_item("Q_OPEN_CONTOUR", "warning",
                           f"轮廓未闭合（缺口 {contour['gap']}），可能影响设备识别",
                           suggestion="检查该轮廓是否应闭合"))

    counters = {"height": 0, "number": 0, "placeholder": 0, "conflict": 0}
    for obj in objects:
        if "height" in (obj.get("assumed") or []):
            counters["height"] += 1
            if counters["height"] <= MAX_ITEMS_PER_CODE:
                items.append(_item("Q_HEIGHT_ASSUMED", "warning",
                                   "高度/层高为模板假定值，未经现场实测", obj["id"], "用照片或实测补录"))
        for issue in obj.pop("_issues", []) or []:
            code = issue.get("code")
            if code == "MISSING_NUMBER":
                counters["number"] += 1
                if counters["number"] <= MAX_ITEMS_PER_CODE:
                    items.append(_item("Q_MISSING_NUMBER", "warning",
                                       f"{obj['id']} 缺少图纸编号，来源编号为句柄", obj["id"],
                                       "人工补录业务编号后重新导入"))
            elif code == "DUPLICATE_NUMBER":
                counters["conflict"] += 1
                items.append(_item("Q_DUPLICATE_NUMBER", "error",
                                   issue.get("message", "设备编号重复"), obj["id"],
                                   "确认哪一个是真实设备，删除或重编号后再导入"))
            elif code == "PLACEHOLDER":
                counters["placeholder"] += 1
                items.append(_item("Q_PLACEHOLDER", "warning",
                                   issue.get("message", "未知设备按占位处理"), obj["id"],
                                   "补录图层/块名/编号或人工指定模板"))

    counts = {"error": 0, "warning": 0, "info": 0}
    for item in items:
        counts[item["severity"]] = counts.get(item["severity"], 0) + 1
    return {
        "schemaVersion": 1,
        "status": "fail" if counts["error"] else ("warning" if counts["warning"] else "pass"),
        "blocking": counts["error"] > 0,
        "counts": counts,
        "items": items,
        "summary": {
            "objects": len(objects),
            "assumedHeights": counters["height"],
            "missingNumbers": counters["number"],
            "placeholders": counters["placeholder"],
            "conflicts": counters["conflict"],
        },
    }
