"""照片标定求解（P4）。

输入：≥6 组 2D 像素 ↔ 3D 世界对应点、独立验证点、图像大小与校验阈值。
输出：相机内外参、逐点重投影误差、独立验证统计、证据等级。

方法：
1. Hartley 归一化 + DLT 求投影矩阵（数值稳定，不需要初值）；
2. RQ 分解得到 K、R，修正符号与尺度，得到相机中心；
3. 有 scipy 时用最小二乘按重投影误差做一次非线性优化；
4. 在**独立验证点**上统计误差——求解点只用于拟合，不能自证精度。

边界：只处理无畸变或已校正图像（distortion=none）；畸变系数需要现场标定板，
本模块不猜。像素坐标以图像左上角为原点、y 向下（OpenCV 约定）。
"""

from __future__ import annotations

import hashlib
import io
import math

try:  # numpy 是可选依赖：缺失时给出明确错误，而不是悄悄降级成"看起来成功"
    import numpy as np
except ImportError:  # pragma: no cover
    np = None


class SolverError(RuntimeError):
    pass


MAX_MEDIAN_PX = 2.0
MAX_P95_PX = 4.0
E2_WORLD_MEDIAN_MM = 20.0
MAX_POINTS_PER_GROUP = 128


def _require_numpy():
    if np is None:
        raise SolverError("照片标定需要 numpy；请在后端机器安装 requirements.txt 中的可选依赖")


def inspect_image(content: bytes, expected: dict) -> dict:
    """核对锚点所用的 EXIF 显示方向与原始照片尺寸，保留文件身份。"""
    try:
        from PIL import Image
    except ImportError as error:  # pragma: no cover
        raise SolverError("照片标定需要 Pillow；请安装 requirements.txt 中的可选依赖") from error
    try:
        with Image.open(io.BytesIO(content), formats=("JPEG", "PNG")) as source:
            orientation = source.getexif().get(274, 1)
            width, height = source.size
    except (OSError, ValueError, Image.DecompressionBombError) as error:
        raise SolverError("无法读取 JPEG/PNG 照片的尺寸或方向") from error
    if orientation in (5, 6, 7, 8):
        width, height = height, width
    if width != expected.get("width") or height != expected.get("height"):
        raise SolverError(f"照片显示尺寸为 {width}×{height}，与锚点尺寸不符；请重新加载照片后选点")
    return {**expected, "exifOrientation": orientation if orientation in range(1, 9) else 1,
            "originalHash": f"sha256:{hashlib.sha256(content).hexdigest()}"}


def _as_points(points, key, image):
    if not isinstance(points, list) or len(points) > MAX_POINTS_PER_GROUP:
        raise SolverError(f"{key} 必须是最多 {MAX_POINTS_PER_GROUP} 个点的数组")
    pixels = []
    worlds = []
    for index, point in enumerate(points):
        try:
            u, v = map(float, point["pixel"])
            x, y, z = map(float, point["world"])
        except (KeyError, TypeError, ValueError, OverflowError) as error:
            raise SolverError(f"{key}[{index}] 需要 pixel=[u,v] 与 world=[x,y,z]：{error}") from error
        if not all(map(math.isfinite, (u, v, x, y, z))):
            raise SolverError(f"{key}[{index}] 的坐标必须是有限数值")
        if image.get("pixelSpace") == "exif-oriented" and not (
                0 <= u < image["width"] and 0 <= v < image["height"]):
            raise SolverError(f"{key}[{index}] 的像素坐标超出照片范围")
        pixels.append((u, v))
        worlds.append((x, y, z))
    return np.array(pixels, dtype=float).reshape(-1, 2), np.array(worlds, dtype=float).reshape(-1, 3)


def _validate_independence(solve_pixels, solve_worlds, validate_pixels, validate_worlds):
    pixels = np.concatenate((solve_pixels, validate_pixels))
    worlds = np.concatenate((solve_worlds, validate_worlds))
    for index, (pixel, world) in enumerate(zip(pixels, worlds)):
        if (np.linalg.norm(pixels[:index] - pixel, axis=1) < 1e-4).any() or (
                np.linalg.norm(worlds[:index] - world, axis=1) < 1e-6).any():
            raise SolverError("控制点有重复的照片或世界坐标；独立验证点不能复用求解点")


def _quality_settings(payload, image):
    supplied = payload.get("tolerance") or {}
    if not isinstance(supplied, dict):
        raise SolverError("tolerance 必须是对象")
    settings = {
        "minAnchorCount": supplied.get("minAnchorCount", 6),
        "minValidationCount": supplied.get("minValidationCount", 4),
        "maxMedianPx": supplied.get("maxMedianPx", MAX_MEDIAN_PX),
        "maxP95Px": supplied.get("maxP95Px", MAX_P95_PX),
        "referenceWidth": supplied.get("referenceWidth"),
    }
    for key, minimum in (("minAnchorCount", 6), ("minValidationCount", 1)):
        value = settings[key]
        if type(value) is not int or not minimum <= value <= MAX_POINTS_PER_GROUP:
            raise SolverError(f"{key} 必须是 {minimum}–{MAX_POINTS_PER_GROUP} 范围内的整数")
    for key in ("maxMedianPx", "maxP95Px"):
        value = settings[key]
        if type(value) not in (int, float) or not math.isfinite(value) or value <= 0:
            raise SolverError(f"{key} 必须是有限正数")
    if settings["maxMedianPx"] > settings["maxP95Px"]:
        raise SolverError("中位误差阈值不能大于 P95 阈值")
    reference_width = settings["referenceWidth"]
    if reference_width is not None and (type(reference_width) is not int or reference_width < 1):
        raise SolverError("referenceWidth 必须是正整数")
    requires_dimensions = reference_width is not None or image.get("pixelSpace") == "exif-oriented"
    if requires_dimensions and any(type(image.get(key)) is not int or image[key] < 1 for key in ("width", "height")):
        raise SolverError("标定需要原始显示方向下的照片宽度和高度（正整数像素）")
    pixel_scale = reference_width / image["width"] if reference_width is not None else 1.0
    return settings, pixel_scale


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
    world_spread = np.linalg.svd(worlds - worlds.mean(axis=0), compute_uv=False)
    if world_spread[-1] <= world_spread[0] * 1e-5:
        raise SolverError("求解点共面或接近共面；请同时选用不同深度和高度的点")
    t_pixel, normalized_pixels = _normalize(pixels)
    t_world, normalized_worlds = _normalize(worlds)
    rows = []
    for (u, v), (x, y, z) in zip(normalized_pixels, normalized_worlds):
        rows.append([x, y, z, 1, 0, 0, 0, 0, -u * x, -u * y, -u * z, -u])
        rows.append([0, 0, 0, 0, x, y, z, 1, -v * x, -v * y, -v * z, -v])
    _, singular_values, vt = np.linalg.svd(np.array(rows, dtype=float), full_matrices=False)
    if singular_values[-2] <= singular_values[0] * 1e-8:
        raise SolverError("控制点分布退化，无法确定唯一投影；请在照片中分散选点")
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


def _refine_projection(projection, pixels, worlds):
    """固定投影矩阵的一个非零元素，优化其余 11 个自由参数。"""
    try:
        from scipy.optimize import least_squares
    except ImportError:
        return projection

    initial = projection.reshape(-1).copy()
    pivot = np.argmax(np.abs(initial))
    initial /= abs(initial[pivot])
    free = np.arange(initial.size) != pivot

    def matrix(params):
        values = initial.copy()
        values[free] = params
        return values.reshape(3, 4)

    def residual(params):
        return (_project_with_p(matrix(params), worlds) - pixels).ravel()

    try:
        result = least_squares(residual, initial[free], max_nfev=200)
    except (ValueError, np.linalg.LinAlgError):
        return projection
    candidate = matrix(result.x)
    return candidate if result.success and np.isfinite(candidate).all() else projection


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
    """点到相应视线的横向残差（mm），无法测量沿射线的深度误差。"""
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


def _point_results(pixels, worlds, projected, errors):
    return [
        {"pixel": pixel.tolist(), "world": world.tolist(),
         "projectedPixel": prediction.round(4).tolist(), "errorPx": round(float(error), 3)}
        for pixel, world, prediction, error in zip(pixels, worlds, projected, errors)
    ]


def solve(payload: dict) -> dict:
    """按 photo-calibration 契约求解，返回 calibration 对象（未落库）。"""
    _require_numpy()
    image = payload.get("image") or {}
    if not isinstance(image, dict):
        raise SolverError("image 必须是对象")
    settings, pixel_scale = _quality_settings(payload, image)
    pixels, worlds = _as_points(payload.get("solvePoints") or [], "solvePoints", image)
    validate_pixels, validate_worlds = _as_points(payload.get("validatePoints") or [], "validatePoints", image)
    minimum_anchors = settings["minAnchorCount"]
    if len(pixels) < minimum_anchors:
        raise SolverError(f"求解点至少 {minimum_anchors} 组，当前 {len(pixels)} 组")
    _validate_independence(pixels, worlds, validate_pixels, validate_worlds)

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
    all_in_front = bool((_depths_of(projection, worlds) > 0).all())
    if mirrored or not all_in_front:
        raise SolverError("无法得到有效相机姿态；请检查照片对应点与世界坐标的顺序")

    result = {
        "image": {key: image[key] for key in ("width", "height", "pixelSpace", "exifOrientation", "capturedAt", "originalHash")
                  if key in image},
        "camera": {
            "intrinsics": {
                "fx": round(float(k[0, 0]), 4), "fy": round(float(k[1, 1]), 4),
                "cx": round(float(k[0, 2]), 4), "cy": round(float(k[1, 2]), 4),
                "skew": round(float(k[0, 1]), 4),
                "width": image.get("width"), "height": image.get("height"),
            },
            "distortion": {"model": "none", "coefficients": []},
            "pose": {
                "convention": "opencv-world-to-camera",
                "matrixDirection": "world-to-camera",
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
            "allInFront": all_in_front,
        },
        "points": {"solve": _point_results(pixels, worlds, solve_projection, solve_errors), "validate": []},
    }

    if len(validate_pixels):
        projected = _project_with_p(projection, validate_worlds)
        errors = np.linalg.norm(projected - validate_pixels, axis=1)
        world_errors = _world_error(k, rotation, translation, validate_pixels, validate_worlds)
        median_px = float(np.median(errors))
        p95_px = float(np.percentile(errors, 95))
        reference_median_px = median_px * pixel_scale
        reference_p95_px = p95_px * pixel_scale
        median_mm = round(float(np.median(world_errors)), 1) if world_errors else None
        result["validate"] = {
            "count": int(len(errors)),
            "medianPx": round(median_px, 3),
            "p95Px": round(p95_px, 3),
            "maxPx": round(float(errors.max()), 3),
            "referenceMedianPx": round(reference_median_px, 3),
            "referenceP95Px": round(reference_p95_px, 3),
            "worldMedianMm": median_mm,
            "rayMedianMm": median_mm,
            "allInFront": bool((_depths_of(projection, validate_worlds) > 0).all()),
        }
        result["points"]["validate"] = _point_results(validate_pixels, validate_worlds, projected, errors)
        passed = (reference_median_px <= settings["maxMedianPx"] and
                  reference_p95_px <= settings["maxP95Px"] and
                  result["validate"]["allInFront"] and len(errors) >= settings["minValidationCount"])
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
        result["validate"] = {
            "count": 0, "medianPx": None, "p95Px": None, "referenceMedianPx": None,
            "referenceP95Px": None, "worldMedianMm": None, "rayMedianMm": None,
        }

    result["solver"] = {"name": "dlt+ba", "version": "1.1"}
    result["tolerance"] = {**settings, "medianPx": settings["maxMedianPx"], "p95Px": settings["maxP95Px"]}
    return result
