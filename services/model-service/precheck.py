"""DXF 文件预检（P2-01）。

预检只回答"这份文件能不能进入解析"，不判断图纸对不对：

    能读 → 结构完整 → 单位可信 → 范围可信 → 没有代理对象/损坏项

结论分三档：`fail` 阻断（不建作业产出）、`warning` 允许继续但必须在导入页展示、
`pass` 无问题。每条问题都带稳定错误码与建议，前端按 code 展示而不是解析中文。
"""

from __future__ import annotations

import hashlib
import os

from dxf_reader import INSUNITS_SCALE, DxfError, parse_dxf

# 支持到 R2018(AC1032)；更早版本按警告处理，更晚版本按阻断处理（未验证过的格式）。
KNOWN_VERSIONS = {
    "AC1009": "R12",
    "AC1012": "R13",
    "AC1014": "R14",
    "AC1015": "R2000",
    "AC1018": "R2004",
    "AC1021": "R2007",
    "AC1024": "R2010",
    "AC1027": "R2013",
    "AC1032": "R2018",
}
OLD_VERSIONS = {"AC1009", "AC1012", "AC1014"}


def _issue(severity: str, code: str, message: str, suggestion: str = "") -> dict:
    return {"severity": severity, "code": code, "message": message, "suggestion": suggestion}


def precheck(path: str, options: dict | None = None) -> tuple[dict, dict | None]:
    """返回 (报告, 解析结果)。解析失败时解析结果为 None，报告为 fail。"""
    settings = options or {}
    max_bytes = int(settings.get("maxBytes") or 100 * 1024 * 1024)
    issues: list[dict] = []
    report: dict = {"schemaVersion": 1, "status": "pass", "file": {}, "drawing": {}, "issues": issues}

    if not os.path.exists(path):
        issues.append(_issue("error", "PRECHECK_MISSING", "文件不存在。", "重新上传资产"))
        report["status"] = "fail"
        return report, None

    size = os.path.getsize(path)
    with open(path, "rb") as handle:
        head = handle.read(64)
        handle.seek(0)
        digest = hashlib.sha256()
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)

    report["file"] = {
        "sizeBytes": size,
        "sha256": "sha256:" + digest.hexdigest(),
        "binary": head.startswith(b"AutoCAD Binary DXF"),
    }
    if size == 0:
        issues.append(_issue("error", "PRECHECK_EMPTY", "文件为空。", "重新导出 DXF"))
        report["status"] = "fail"
        return report, None
    if size > max_bytes:
        issues.append(_issue("error", "PRECHECK_TOO_LARGE", f"文件超过 {max_bytes // 1024 // 1024} MB。",
                             "拆分图纸或提高上限"))
        report["status"] = "fail"
        return report, None
    if report["file"]["binary"]:
        issues.append(_issue("error", "PRECHECK_BINARY_DXF",
                             "这是二进制 DXF，当前只支持 ASCII DXF。", "另存为 ASCII DXF 后重试"))
        report["status"] = "fail"
        return report, None

    try:
        parsed = parse_dxf(path)
    except DxfError as error:
        issues.append(_issue("error", "PRECHECK_PARSE", f"图纸结构不可解析：{error}", "用 CAD 修复后重新导出"))
        report["status"] = "fail"
        return report, None
    except Exception as error:  # noqa: BLE001 - 预检必须把任何异常变成报告，而不是 500
        issues.append(_issue("error", "PRECHECK_PARSE", f"解析异常：{type(error).__name__}: {error}",
                             "附上该图纸反馈给开发"))
        report["status"] = "fail"
        return report, None

    version = (parsed.get("version") or "").upper()
    insunits = parsed.get("insunits")
    measurement = parsed.get("measurement")
    entity_count = len(parsed.get("entities") or [])
    report["drawing"] = {
        "version": version,
        "versionName": KNOWN_VERSIONS.get(version, "unknown"),
        "insunits": insunits,
        "unitName": {1: "in", 2: "ft", 4: "mm", 5: "cm", 6: "m"}.get(insunits, "unspecified"),
        "measurement": measurement,
        "entities": entity_count,
        "blocks": sorted((parsed.get("blocks") or {}).keys()),
        "styles": parsed.get("styles", []),
        "extents": {"min": parsed.get("extmin"), "max": parsed.get("extmax")},
        "proxyCount": parsed.get("proxyCount", 0),
    }

    if not version:
        issues.append(_issue("warning", "PRECHECK_VERSION_MISSING", "图纸缺少 $ACADVER 版本标记。",
                             "确认导出设置，或按 R2000+ 重新导出"))
    elif version not in KNOWN_VERSIONS:
        issues.append(_issue("error", "PRECHECK_VERSION_UNSUPPORTED",
                             f"未验证的 DXF 版本 {version}。", "另存为 R2018(AC1032) 或更早版本"))
    elif version in OLD_VERSIONS:
        issues.append(_issue("warning", "PRECHECK_VERSION_OLD",
                             f"图纸版本较旧（{KNOWN_VERSIONS[version]}），块/属性信息可能不完整。",
                             "尽量用 R2000 以上版本导出"))

    if insunits is None or insunits == 0:
        issues.append(_issue("warning", "PRECHECK_UNITS_MISSING",
                             "图纸未标注单位（$INSUNITS=0），当前按毫米处理。",
                             "在 CAD 中设置插入单位，或在导入时人工确认"))
    elif insunits not in INSUNITS_SCALE:
        issues.append(_issue("warning", "PRECHECK_UNITS_UNSUPPORTED",
                             f"未支持的单位代码 $INSUNITS={insunits}，按毫米处理。", "改为 mm/cm/m"))
    if insunits in (1, 2) and measurement == 1:
        issues.append(_issue("warning", "PRECHECK_UNITS_MISMATCH",
                             "英制单位与公制测量标记（$MEASUREMENT=1）冲突。", "确认单位后再导入"))

    if not parsed.get("extmin") or not parsed.get("extmax"):
        issues.append(_issue("warning", "PRECHECK_EXTENTS_MISSING", "图纸未写图限（$EXTMIN/$EXTMAX）。",
                             "不影响解析，但无法做图框剔除校验"))
    if entity_count == 0:
        issues.append(_issue("error", "PRECHECK_NO_ENTITIES", "图纸的 ENTITIES 段没有任何实体。",
                             "检查是否只导出了布局空间"))
    if parsed.get("proxyCount"):
        issues.append(_issue("warning", "PRECHECK_PROXY_ENTITIES",
                             f"存在 {parsed['proxyCount']} 个代理对象（ACAD_PROXY_ENTITY），不会参与建模。",
                             "让原设计方提供可编辑图纸"))
    unknown = parsed.get("unknown") or {}
    if unknown:
        detail = "、".join(f"{name}×{count}" for name, count in sorted(unknown.items()))
        issues.append(_issue("warning", "PRECHECK_UNKNOWN_ENTITIES",
                             f"存在未支持实体：{detail}。", "这些实体不会参与建模，需人工确认是否关键"))
    if parsed.get("styles"):
        issues.append(_issue("info", "PRECHECK_STYLES",
                             f"文字样式：{'、'.join(parsed['styles'])}（仅记录，不影响几何）。"))

    report["status"] = _status_of(issues)
    return report, parsed


def _status_of(issues: list[dict]) -> str:
    if any(issue["severity"] == "error" for issue in issues):
        return "fail"
    if any(issue["severity"] == "warning" for issue in issues):
        return "warning"
    return "pass"
