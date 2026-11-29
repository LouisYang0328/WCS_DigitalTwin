"""照片标定求解器自检（P4，合成相机）。

合成数据的价值：证明"求解—验证"链路与误差口径是对的，**不**代表现场精度。
真实现场验收必须用实拍照片 + 独立控制点（P4 退出条件）。

运行：python tests/modeling/check-photo-calibration.py
"""

from __future__ import annotations

import io
import json
import pathlib
import sys
from unittest.mock import patch

import numpy as np
from PIL import Image

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "services" / "model-service"))

from photo.calibrate import SolverError, rotation_from_vector, solve  # noqa: E402
from worker import WorkerError, process  # noqa: E402

ROTATION = rotation_from_vector(np.array([0.35, -0.22, 0.12]))
CENTER = np.array([18.0, 7.5, -6.0])
TRANSLATION = -ROTATION @ CENTER
INTRINSICS = np.array([[1400.0, 0, 960.0], [0, 1390.0, 540.0], [0, 0, 1.0]])


def check(condition: bool, message: str, payload=None) -> None:
    if condition:
        return
    print("FAIL:", message)
    if payload is not None:
        print(payload)
    sys.exit(1)


def camera_depth(points):
    return (ROTATION @ np.array(points).T).T + TRANSLATION


def pixels(points):
    camera = camera_depth(points)
    projected = (INTRINSICS @ camera.T).T
    return projected[:, :2] / camera[:, 2:3]


def sample(rng, count: int):
    points = []
    while len(points) < count:
        candidate = [rng.uniform(-10, 40), rng.uniform(0, 12), rng.uniform(-30, 10)]
        if camera_depth([candidate])[0, 2] > 2.0:
            points.append(candidate)
    return points


def payload(solve_points, validate_points):
    return {
        "image": {"width": 1920, "height": 1080},
        "solvePoints": [{"pixel": [float(u), float(v)], "world": w}
                        for (u, v), w in zip(pixels(solve_points), solve_points)],
        "validatePoints": [{"pixel": [float(u), float(v)], "world": w}
                           for (u, v), w in zip(pixels(validate_points), validate_points)],
    }


def check_workbench_calibration(rng):
    # 在工作台使用的 EXIF 显示像素空间生成相机和两组独立 3D 点。
    # 照片宽度是参考宽度的两倍，验证像素故意偏移 4px。
    width, height = 3840, 2160
    intrinsics = np.array([[2800, 35, 1900], [0, 2780, 1020], [0, 0, 1]])

    def anchors(count, offset):
        points = []
        for _ in range(count):
            pixel = np.array([rng.uniform(100, width - 100), rng.uniform(100, height - 100), 1])
            camera = np.linalg.solve(intrinsics, pixel) * rng.uniform(10, 32)
            world = ROTATION.T @ (camera - TRANSLATION)
            points.append({"pixel": [pixel[0] + offset, pixel[1]], "world": world.tolist()})
        return points

    config = {"minAnchorCount": 8, "minValidationCount": 4,
              "maxMedianPx": 2.1, "maxP95Px": 2.2, "referenceWidth": 1920}
    data = {"photoAssetId": "test-photo", "sceneId": "warehouse", "sceneVersion": "draft-3",
            "image": {"width": width, "height": height, "pixelSpace": "exif-oriented"},
            "tolerance": config, "solvePoints": anchors(8, 0), "validatePoints": anchors(5, 4)}
    photo = io.BytesIO()
    exif = Image.Exif()
    exif[274] = 6
    Image.new("RGB", (height, width)).save(photo, format="JPEG", exif=exif)
    job = {"kind": "photo.calibrate", "projectCode": "test", "asset": {"id": "test-photo", "kind": "photo"},
           "inputJson": json.dumps(data)}
    with patch("worker.call", return_value=photo.getvalue()) as download:
        status, output = process(job)
    download.assert_called_once_with("GET", "/api/modeling/worker/assets/test-photo?project=test", raw=True)
    check(status == "succeeded" and output["sceneVersion"] == "draft-3", "作业输出保留场景版本")
    result = output["calibration"]
    check(result["image"]["exifOrientation"] == 6 and result["image"]["originalHash"].startswith("sha256:"),
          "保留来源照片方向和哈希", result["image"])
    check(result["status"] == "pass", "4px 偏差按参考宽度折为 2px，应通过", result)
    check(result["validate"]["medianPx"] == 4 and result["validate"]["referenceMedianPx"] == 2,
          "原图像素与参考宽度像素应分别报告", result["validate"])
    check(solve({**data, "tolerance": {**config, "maxMedianPx": 1.8}})["status"] == "fail",
          "收紧项目中位误差门槛必须改变判定")
    check(solve({**data, "tolerance": {**config, "minValidationCount": 6}})["status"] == "fail",
          "独立验证点数少于项目门槛时必须拒绝")

    camera = result["camera"]
    pose = camera["pose"]
    intr = camera["intrinsics"]
    restored_k = np.array([[intr["fx"], intr["skew"], intr["cx"]],
                           [0, intr["fy"], intr["cy"]], [0, 0, 1]])
    check(pose["convention"] == "opencv-world-to-camera" and np.allclose(intrinsics, restored_k, atol=1e-3),
          "完整内参与外参约定应可用于同视角投影", camera)
    for entry in result["points"]["validate"]:
        xyz = np.array(pose["rotation"]).reshape(3, 3) @ entry["world"] + pose["translation"]
        uvw = restored_k @ xyz
        check(np.allclose(uvw[:2] / uvw[2], entry["projectedPixel"], atol=1e-3), "保存的相机必须复现验证点投影")

    def expect_solver_error(invalid, detail):
        try:
            solve(invalid)
        except SolverError as error:
            check(detail in str(error), f"应报告 {detail}", str(error))
        else:
            check(False, f"无效锚点应被拒绝：{detail}")

    expect_solver_error({**data, "solvePoints": data["solvePoints"][:7]}, "至少 8")
    expect_solver_error({**data, "validatePoints": [data["solvePoints"][0]]}, "独立验证点")
    coplanar = [{**point, "world": [*point["world"][:2], 0]} for point in data["solvePoints"]]
    expect_solver_error({**data, "solvePoints": coplanar}, "共面")
    outside = [{**data["solvePoints"][0], "pixel": [width, 0]}, *data["solvePoints"][1:]]
    expect_solver_error({**data, "solvePoints": outside}, "超出照片范围")

    wrong_size = {**data, "image": {**data["image"], "width": height, "height": width}}
    with patch("worker.call", return_value=photo.getvalue()):
        try:
            process({**job, "inputJson": json.dumps(wrong_size)})
        except WorkerError as error:
            check("尺寸不符" in str(error), "照片尺寸冲突应返回可理解错误", str(error))
        else:
            check(False, "原尺寸错用时应拒绝带 EXIF 的照片")


def main() -> int:
    rng = np.random.default_rng(11)
    solve_world = sample(rng, 10)
    validate_world = sample(rng, 10)
    clean = payload(solve_world, validate_world)

    result = solve(clean)
    check(result["status"] == "pass", "无噪声数据应通过", result)
    check(result["evidenceLevel"] == "E2", f"10 个验证点应达到 E2，实际 {result['evidenceLevel']}")
    check(result["validate"]["medianPx"] <= 1e-6, "无噪声重投影误差应接近 0", result["validate"])
    center = result["camera"]["pose"]["center"]
    check(all(abs(center[i] - CENTER[i]) < 1e-3 for i in range(3)), f"相机中心未复现：{center}")
    check(abs(result["camera"]["intrinsics"]["fx"] - 1400) < 1e-3, "焦距 fx 未复现")
    check(result["solve"]["allInFront"] is True, "求解点应全部位于相机前方")
    check(result["camera"]["pose"]["mirrored"] is False, "正确符号下姿态不应是反射")

    noisy = []
    for point, (u, v) in zip(solve_world, pixels(solve_world)):
        noisy.append({"pixel": [float(u + rng.normal(0, 0.4)), float(v + rng.normal(0, 0.4))], "world": point})
    jittered = solve({**clean, "solvePoints": noisy})
    check(jittered["status"] == "pass", "0.4px 抖动应在容差内", jittered["validate"])
    check(jittered["validate"]["medianPx"] < 0.5, "抖动后的中位误差应小于 0.5px", jittered["validate"])
    check(jittered["validate"]["worldMedianMm"] < 20.0, "世界误差应小于 20mm", jittered["validate"])

    rough = []
    for point, (u, v) in zip(solve_world, pixels(solve_world)):
        rough.append({"pixel": [float(u + rng.normal(0, 3)), float(v + rng.normal(0, 3))], "world": point})
    degraded = solve({**clean, "solvePoints": rough})
    check(degraded["status"] == "fail", "3px 抖动应判 fail（不能虚报精度）", degraded["validate"])
    check(degraded["evidenceLevel"] == "E0", "失败时证据等级应为 E0")

    # 没有独立验证点 -> unverified，而不是 pass
    unchecked = solve({**clean, "validatePoints": []})
    check(unchecked["status"] == "unverified", "缺少验证点时必须 unverified", unchecked)
    check(unchecked["evidenceLevel"] == "E0", "unverified 不得标成 E1/E2")

    # 控制点不足 6 组应直接报错
    try:
        solve({**clean, "solvePoints": clean["solvePoints"][:5]})
    except Exception as error:  # noqa: BLE001
        check("至少 6" in str(error), f"错误信息应说明控制点不足：{error}")
    else:
        check(False, "5 个控制点应报错")

    check_workbench_calibration(rng)
    print("PASS: 合成数据下相机参数与误差复现正确（无噪声 0px / 0.4px 抖动 pass / 3px 抖动 fail）。")
    print("PASS: 缺少验证点判 unverified，控制点不足 6 组直接报错。")
    print("PASS: 工作台作业核对 EXIF 尺寸、项目误差门槛与相机投影，拒绝重复、共面和越界点。")
    print("注意：以上为合成相机结论，现场精度仍需实拍照片与独立控制点验证（P4 退出条件）。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
