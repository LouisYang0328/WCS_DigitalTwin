#!/usr/bin/env python3
"""WCS 建模 Worker（P1 最小实现，仅标准库）。

职责：领取作业 → 下载资产 → 解析 DXF → 生成 SceneDocument → 回传结果并续租。
网关负责鉴权、登记、调度与校验；Worker 不保存业务状态，重启后从队列继续。

用法：
    MODEL_WORKER_TOKEN=<令牌> python worker.py            # 常驻轮询
    MODEL_WORKER_TOKEN=<令牌> python worker.py --once      # 领一个作业后退出（PoC/CI）

环境变量：
    WCS_GATEWAY_URL      默认 http://127.0.0.1:5080
    MODEL_WORKER_TOKEN   Worker 共享令牌（服务端 Modeling:WorkerToken）
    MODEL_WORKER_NAME    默认 model-worker-1
    MODEL_WORKER_POLL    空闲轮询间隔秒数，默认 2
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import time
import urllib.error
import urllib.request

from dxf_reader import DxfError, describe, parse_dxf
from photo.calibrate import SolverError as CalibrationError, inspect_image
from photo.calibrate import solve as solve_calibration
from precheck import precheck
from scene_builder import SceneBuildError, build_scene

GATEWAY = os.environ.get("WCS_GATEWAY_URL", "http://127.0.0.1:5080").rstrip("/")
TOKEN = os.environ.get("MODEL_WORKER_TOKEN", "")
NAME = os.environ.get("MODEL_WORKER_NAME", "model-worker-1")
POLL_SECONDS = float(os.environ.get("MODEL_WORKER_POLL", "2"))
TIMEOUT = float(os.environ.get("MODEL_WORKER_TIMEOUT", "60"))


class WorkerError(Exception):
    pass


def call(method: str, path: str, payload=None, raw: bool = False):
    """统一请求入口；404 视为"功能未启用/无作业"，返回 None 而不是抛错。"""
    data = None
    headers = {"X-Model-Worker-Token": TOKEN}
    if payload is not None:
        data = json.dumps(payload).encode("utf-8")
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(GATEWAY + path, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=TIMEOUT) as response:
            body = response.read()
            if response.status == 204:
                return None
            return body if raw else json.loads(body.decode("utf-8"))
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        detail = error.read().decode("utf-8", "replace")
        raise WorkerError(f"{method} {path} → HTTP {error.code}: {detail[:300]}") from error


def download(asset: dict, project: str) -> str:
    suffix = os.path.splitext(asset.get("displayName") or asset.get("fileName") or "asset.dxf")[1] or ".dxf"
    handle = tempfile.NamedTemporaryFile(prefix="wcs-model-", suffix=suffix, delete=False)
    handle.close()
    content = call("GET", f"/api/modeling/worker/assets/{asset['id']}?project={project}", raw=True)
    if content is None:
        raise WorkerError("资产下载失败：接口返回 404")
    with open(handle.name, "wb") as output:
        output.write(content)
    return handle.name


def process(job: dict) -> tuple[str, dict]:
    """返回 (作业状态, 输出)。质量清单有阻断项时状态为 waiting_input，不能标成成功。"""
    kind = job.get("kind") or ""
    if kind == "photo.calibrate":
        return process_photo(job)
    if kind.startswith("photo."):
        raise WorkerError(f"不支持的照片作业：{kind}")
    project = job["projectCode"]
    asset = job.get("asset")
    if not asset:
        raise WorkerError("作业没有关联资产，无法解析图纸")
    options = {}
    if job.get("inputJson"):
        try:
            options = json.loads(job["inputJson"]) or {}
        except json.JSONDecodeError as error:
            raise WorkerError(f"作业输入不是合法 JSON：{error}") from error

    path = download(asset, project)
    precheck_report, parsed = precheck(path, options.get("precheck") or {})
    if parsed is None:
        raise WorkerError("预检未通过：" + "；".join(
            issue["message"] for issue in precheck_report.get("issues", []) if issue["severity"] == "error"))

    scene = build_scene(parsed, {
        "project": project,
        "sceneId": options.get("sceneId") or project + "-cad",
        "version": options.get("version") or "draft-1",
        "floors": options.get("floors"),
        "assetId": asset.get("id"),
        "hash": "sha256:" + (asset.get("sha256") or ""),
        "precheck": precheck_report,
        "cleanup": options.get("cleanup") or {},
        "flatten": options.get("flatten") or {},
        "mapping": options.get("mapping") or {},
    })
    quality_report = scene.get("quality") or {}
    status = "waiting_input" if quality_report.get("blocking") else "succeeded"
    return status, {
        "sceneDocument": scene,
        "precheck": precheck_report,
        "coverage": scene.get("coverage"),
        "cleanup": scene.get("cleanup"),
        "quality": quality_report,
        "entities": describe(parsed),
        "classification": scene.get("classification", {}),
    }


def process_photo(job: dict) -> tuple[str, dict]:
    """照片标定：核验照片显示尺寸，求解工作台标注的 2D–3D 对应点。"""
    options = {}
    if job.get("inputJson"):
        try:
            options = json.loads(job["inputJson"]) or {}
        except json.JSONDecodeError as error:
            raise WorkerError(f"标定输入不是合法 JSON：{error}") from error
    if not isinstance(options, dict):
        raise WorkerError("标定输入必须是 JSON 对象")
    try:
        image = options.get("image")
        if isinstance(image, dict) and image.get("pixelSpace") == "exif-oriented":
            asset = job.get("asset") or {}
            if asset.get("kind") != "photo" or asset.get("id") != options.get("photoAssetId"):
                raise WorkerError("标定作业没有关联指定照片")
            content = call("GET", f"/api/modeling/worker/assets/{asset['id']}?project={job['projectCode']}", raw=True)
            if content is None:
                raise WorkerError("标定照片文件不存在")
            options["image"] = inspect_image(content, image)
        solution = solve_calibration(options)
    except CalibrationError as error:
        raise WorkerError(f"标定求解失败：{error}") from error
    return "succeeded", {
        "photoAssetId": options.get("photoAssetId"),
        "sceneId": options.get("sceneId"),
        "sceneVersion": options.get("sceneVersion"),
        "calibration": solution,
    }


def report(job: dict, status: str, output=None, error=None) -> None:
    payload = {
        "worker": NAME,
        "status": status,
        "progress": 100 if status in ("succeeded", "waiting_input") else 0,
        "stage": "done" if status in ("succeeded", "waiting_input") else status,
        "output": output,
        "error": error,
    }
    result = call("POST", f"/api/modeling/worker/jobs/{job['id']}/result", payload)
    if result is None:
        print(f"  结果回传被拒绝或端点未启用：{job['id']}", file=sys.stderr)
        return
    validation = result.get("validation") or {}
    print(f"  status={result['job']['status']} validation={validation.get('status', '-')}")
    if result.get("discarded"):
        print(f"  {result.get('reason', '')}")


def handle(job: dict) -> None:
    print(f"claimed {job['id']} kind={job['kind']} project={job['projectCode']} attempt={job['attempt']}")
    # 解析前先心跳一次：租约从领取时刻开始计时，超过租约会被其他 Worker 重新领取。
    call("POST", f"/api/modeling/worker/jobs/{job['id']}/heartbeat")
    try:
        status, output = process(job)
        report(job, status, output=output)
    except (WorkerError, SceneBuildError) as error:
        report(job, "failed", error={"code": "WORKER_FAILED", "detail": str(error)})
    except Exception as error:  # noqa: BLE001 - Worker 必须把任何异常变成作业失败，而不是静默退出
        report(job, "failed", error={"code": "WORKER_CRASH", "detail": f"{type(error).__name__}: {error}"})


def main() -> int:
    if not TOKEN:
        print("MODEL_WORKER_TOKEN 未设置，Worker 无法鉴权。", file=sys.stderr)
        return 2
    once = "--once" in sys.argv
    print(f"worker={NAME} gateway={GATEWAY} mode={'once' if once else 'loop'}")
    while True:
        job = call("POST", "/api/modeling/worker/claim", {"worker": NAME})
        if not job:
            if once:
                print("没有待处理作业。")
                return 0
            time.sleep(POLL_SECONDS)
            continue
        handle(job)
        if once:
            return 0


if __name__ == "__main__":
    sys.exit(main())
