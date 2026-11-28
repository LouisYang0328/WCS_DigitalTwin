"""照片标定求解（P4）。

输入：≥6 组 2D 像素 ↔ 3D 世界 对应点、独立验证点、可选已知内参。
输出：相机内参/外参、2D 重投影误差（px）与独立验证点的世界误差（mm）、证据等级。

方法：
1. Hartley 归一化 + DLT 求投影矩阵（数值稳定，不需要初值）；
2. RQ 分解得到 K、R，修正符号与尺度，得到相机中心；
3. 有 scipy 时用最小二乘按重投影误差做一次非线性优化；
4. 在**独立验证点**上统计误差——求解点只用于拟合，不能自证精度。

边界：只处理无畸变或已校正图像（distortion=none）；畸变系数需要现场标定板，
本模块不猜。像素坐标以图像左上角为原点、y 向下（OpenCV 约定）。
"""

from __future__ import annotations

import math

try:  # numpy 是可选依赖：缺失时给出明确错误，而不是悄悄降级成"看起来成功"
    import numpy as np
except ImportError:  # pragma: no cover
    np = None

SolverError = RuntimeError

MAX_MEDIAN_PX = 2.0
MAX_P95_PX = 4.0
E2_WORLD_MEDIAN_MM = 20.0


def _require_numpy():
    if np is None:
        raise SolverError("照片标定需要 numpy；请在后端机器安装 requirements.txt 中的可选依赖")


def _as_points(points, key):
    if not points or len(points) < 1:
        raise SolverError(f"{key} 至少需要 1 个点")
    pixels = []
    worlds = []
    for index, point in enumerate(points):
        try:
            u, v = point["pixel"]
            x, y, z = point["world"]
        except (KeyError, TypeError, ValueError) as error:
            raise SolverError(f"{key}[{index}] 需要 pixel=[u,v] 与 world=[x,y,z]：{error}") from error
        pixels.append((float(u), float(v)))
        worlds.append((float(x), float(y), float(z)))
    return np.array(pixels, dtype=float), np.array(worlds, dtype=float)


def _normalize(points):
    """Hartley 归一化：质心平移到原点，平均距离缩放到 √2。"""
    centroid = points.mean(axis=0)
    shifted = points - centroid
    if points.shape[1] == 2:
        mean_distance = np.sqrt((shifted ** 2).sum(axis=1)).mean()
        scale = math.sqrt(2) / mean_distance if mean_distance > 1e-12 else 1.0
    else:
        mean_distance = np.sqrt((shifted ** 2).sum(axis=1)).mean()
        scale = math.sqrt(3) / mean_distance if mean_distance > 1e-12 else 1.0
    if points.shape[1] == 2:
        matrix = np.array([[scale, 0, -scale * centroid[0]], [0, scale, -scale * centroid[1]], [0, 0, 1]])
    else:
        matrix = np.array([
            [scale, 0, 0, -scale * centroid[0]],
            [0, scale, 0, -scale * centroid[1]],
            [0, 0, scale, -scale * centroid[2]],
            [0, 0, 0, 1],
        ])
    homogeneous = np.hstack([points, np.ones((points.shape[0], 1))])
    transformed = homogeneous @ matrix.T
    return matrix, transformed[:, :points.shape[1]]


def _dlt(pixels, worlds):
    """归一化 DLT：A·p = 0，取最小奇异值对应的右向量。"""
    t_pixel, normalized_pixels = _normalize(pixels)
    t_world, normalized_worlds = _normalize(worlds)
    rows = []
    for (u, v), (x, y, z) in zip(normalized_pixels, normalized_worlds):
        rows.append([x, y, z, 1, 0, 0, 0, 0, -u * x, -u * y, -u * z, -u])
        rows.append([0, 0, 0, 0, x, y, z, 1, -v * x, -v * y, -v * z, -v])
    _, _, vt = np.linalg.svd(np.array(rows, dtype=float))
    projection = vt[-1].reshape(3, 4)
    projection = np.linalg.inv(t_pixel) @ projection @ t_world
    norm = np.linalg.norm(projection[:, :3])
    if norm < 1e-12:
        raise SolverError("投影矩阵退化：控制点可能共面或重合")
    return projection / norm


def _decompose(projection):
    """RQ 分解得到 K、R、t。

    用 scipy.linalg.rq（数值稳定、无需手写镜像翻转）；scipy 缺失时明确报错。
    分解后强制 K 对角为正；整体符号（P → −P）由调用方按"所有点必须在相机前方"
    的物理约束确定，这里只保证 K 合法。
    """
    try:
        from scipy.linalg import rq
    except ImportError as error:  # pragma: no cover
        raise SolverError("照片标定需要 scipy；请安装 requirements.txt 中的可选依赖") from error

    k_raw, rotation = rq(projection[:, :3])
    signs = np.sign(np.diag(k_raw))
    signs[signs == 0] = 1.0
    flip = np.diag(signs)
    k_signed = k_raw @ flip
    rotation = flip @ rotation
    scale = k_signed[2, 2]
    if abs(scale) < 1e-12:
        raise SolverError("内参矩阵退化：控制点可能共面")
    # 平移必须用"未归一化"的 K 反解：P 的整体尺度 λ 会同时放大 K 与 t，
    # 先归一化 K 再乘 p4 会把相机位置缩放 1/λ 倍（表现为中心落在原点附近）。
    translation = (np.linalg.inv(k_signed) @ projection[:, 3]).reshape(3)
    return k_signed / scale, rotation, translation


def _project(k, rotation, translation, worlds):
    camera = (rotation @ worlds.T).T + translation
    depth = camera[:, 2]
    safe = np.where(np.abs(depth) < 1e-9, 1e-9, depth)
    uvw = (k @ camera.T).T
    return uvw[:, :2] / safe[:, None], depth


def _refine_projection(projection, pixels, worlds):
    """以 DLT 结果为初值，直接优化投影矩阵的 11 个自由参数（固定尺度）。

    只优化重投影误差；相机姿态由分解给出，仅作报告用途——精度判定不依赖分解，
    避免"分解符号选错导致看起来失败"这类与数据无关的波动。
    """
    try:
        from scipy.optimize import least_squares
    except ImportError:
        return projection

    scale = np.linalg.norm(projection)
    initial = (projection / scale).reshape(-1)

    def residual(params):
        p = params.reshape(3, 4)
        projected = _project_with_p(p, worlds)
        return (projected - pixels).ravel()

    try:
        result = least_squares(residual, initial, max_nfev=200)
    except Exception:  # noqa: BLE001 - 优化失败时保留 DLT 结果，误差统计会如实反映
        return projection
    candidate = result.x.reshape(3, 4)
    return candidate if np.linalg.norm(candidate[:, :3]) > 1e-12 else projection


def _project_with_p(projection, worlds):
    homogeneous = np.hstack([worlds, np.ones((worlds.shape[0], 1))])
    projected = (projection @ homogeneous.T).T
    depth = projected[:, 2]
    safe = np.where(np.abs(depth) < 1e-9, 1e-9, depth)
    return projected[:, :2] / safe[:, None]


def _depths_of(projection, worlds):
    homogeneous = np.hstack([worlds, np.ones((worlds.shape[0], 1))])
    return (projection @ homogeneous.T)[2]


def rotation_vector(rotation):
    """旋转矩阵 → 旋转向量（Rodrigues）。"""
    trace = np.trace(rotation)
    angle = math.acos(max(-1.0, min(1.0, (trace - 1) / 2)))
    if angle < 1e-9:
        return np.zeros(3)
    axis = np.array([
        rotation[2, 1] - rotation[1, 2],
        rotation[0, 2] - rotation[2, 0],
        rotation[1, 0] - rotation[0, 1],
    ]) / (2 * math.sin(angle))
    return axis * angle


def rotation_from_vector(vector):
    """旋转向量 → 旋转矩阵（Rodrigues）。"""
    theta = float(np.linalg.norm(vector))
    if theta < 1e-12:
        return np.eye(3)
    axis = vector / theta
    x, y, z = axis
    skew = np.array([[0, -z, y], [z, 0, -x], [-y, x, 0]])
    return np.eye(3) + math.sin(theta) * skew + (1 - math.cos(theta)) * (skew @ skew)


def _world_error(k, rotation, translation, pixels, worlds):
    """像素反向投影到该点所在深度平面，量世界误差（mm）。"""
    body = np.linalg.inv(k) @ np.array([[u, v, 1.0] for u, v in pixels]).T
    direction_world = rotation.T @ body
    camera_center = -rotation.T @ translation
    errors = []
    for index in range(worlds.shape[0]):
        direction = direction_world[:, index]
        target = worlds[index]
        vector = target - camera_center
        denom = float(direction @ direction)
        if denom < 1e-12:
            continue
        scale = float(direction @ vector) / denom
        closest = camera_center + scale * direction
        errors.append(float(np.linalg.norm(closest - target)) * 1000.0)
    return errors


def solve(payload: dict) -> dict:
    """按 photo-calibration 契约求解，返回 calibration 对象（未落库）。"""
    _require_numpy()
    solve_points = payload.get("solvePoints") or []
    validate_points = payload.get("validatePoints") or []
    if len(solve_points) < 6:
        raise SolverError(f"求解点至少 6 组，当前 {len(solve_points)} 组")

    pixels, worlds = _as_points(solve_points, "solvePoints")
    projection = _dlt(pixels, worlds)
    projection = _refine_projection(projection, pixels, worlds)
    # 齐次整体符号（P 与 −P）等价于同一组像素；用"点在相机前方"定符号，
    # 否则会输出一台朝后看、深度全为负的相机（重投影照样为 0）。
    if (_depths_of(projection, worlds) < 0).all():
        projection = -projection
    k, rotation, translation = _decompose(projection)
    mirrored = bool(np.linalg.det(rotation) < 0)

    solve_projection = _project_with_p(projection, worlds)
    solve_errors = np.linalg.norm(solve_projection - pixels, axis=1)
    depths = (projection @ np.hstack([worlds, np.ones((worlds.shape[0], 1))]).T)[2]

    result = {
        "camera": {
            "intrinsics": {
                "fx": round(float(k[0, 0]), 4), "fy": round(float(k[1, 1]), 4),
                "cx": round(float(k[0, 2]), 4), "cy": round(float(k[1, 2]), 4),
                "width": (payload.get("image") or {}).get("width"),
                "height": (payload.get("image") or {}).get("height"),
            },
            "distortion": {"model": "none", "coefficients": []},
            "pose": {
                "convention": "opencv-camera-to-world",
                "rotation": [round(float(value), 8) for value in rotation.reshape(-1)],
                "translation": [round(float(value), 6) for value in translation.reshape(-1)],
                "center": [round(float(value), 6) for value in (-rotation.T @ translation).reshape(-1)],
                "mirrored": mirrored,
            },
        },
        "solve": {
            "count": int(pixels.shape[0]),
            "medianPx": round(float(np.median(solve_errors)), 3),
            "maxPx": round(float(solve_errors.max()), 3),
            "allInFront": bool((depths > 0).all()),
        },
    }

    if len(validate_points) >= 1:
        validate_pixels, validate_worlds = _as_points(validate_points, "validatePoints")
        projected = _project_with_p(projection, validate_worlds)
        errors = np.linalg.norm(projected - validate_pixels, axis=1)
        world_errors = _world_error(k, rotation, translation, validate_pixels, validate_worlds)
        result["validate"] = {
            "count": int(len(errors)),
            "medianPx": round(float(np.median(errors)), 3),
            "p95Px": round(float(np.percentile(errors, 95)), 3),
            "maxPx": round(float(errors.max()), 3),
            "worldMedianMm": round(float(np.median(world_errors)), 1) if world_errors else None,
            "allInFront": bool((_depths_of(projection, validate_worlds) > 0).all()),
        }
        passed = (result["validate"]["medianPx"] <= MAX_MEDIAN_PX and
                  result["validate"]["p95Px"] <= MAX_P95_PX and
                  result["validate"]["allInFront"] and len(errors) >= 4)
        result["status"] = "pass" if passed else "fail"
        evidence = "E1" if passed else "E0"
        world_median = result["validate"]["worldMedianMm"]
        if passed and len(errors) >= 8 and world_median is not None and world_median <= E2_WORLD_MEDIAN_MM:
            evidence = "E2"
        result["evidenceLevel"] = evidence
    else:
        # 没有独立验证点就只能算"未验证"：求解点误差再小也不能自证精度。
        result["status"] = "unverified"
        result["evidenceLevel"] = "E0"
        result["validate"] = {"count": 0, "medianPx": None, "p95Px": None, "worldMedianMm": None}

    result["solver"] = {"name": "dlt+ba", "version": "1.0"}
    result["tolerance"] = {"medianPx": MAX_MEDIAN_PX, "p95Px": MAX_P95_PX}
    return result


def _pose_from_points(k, pixels, worlds):
    """已知内参时用 DLT + K 反解外参（PnP 的线性近似）。"""
    projection = _dlt(pixels, worlds)
    _, rotation, translation = _decompose(projection)
    return rotation, translation
