"""二维仿射与 OCS 基向量（P2-03）。

场景只使用平面 (x, y)，因此这里把变换统一表示成 2×3 仿射：

    x' = a·x + c·y + e
    y' = b·x + d·y + f

块变换的语义按 DXF 规范实现：块内点先减去块基点，再缩放、旋转、平移到插入点，
最后按插入实体的外参（OCS，组码 210/220/230）转到世界坐标系。
外参不是 ±Z 时会按任意轴算法求基向量，并**明确记录**"已忽略 Z 分量"——
不能假装支持三维块而把平面结果算错。
"""

from __future__ import annotations

import math

Matrix = tuple  # (a, b, c, d, e, f)

IDENTITY: Matrix = (1.0, 0.0, 0.0, 1.0, 0.0, 0.0)


def translate(dx: float, dy: float) -> Matrix:
    return (1.0, 0.0, 0.0, 1.0, dx, dy)


def scale(sx: float, sy: float | None = None) -> Matrix:
    return (sx, 0.0, 0.0, sx if sy is None else sy, 0.0, 0.0)


def rotate(degrees: float) -> Matrix:
    rad = math.radians(degrees or 0)
    cos, sin = math.cos(rad), math.sin(rad)
    return (cos, sin, -sin, cos, 0.0, 0.0)


def compose(outer: Matrix, inner: Matrix) -> Matrix:
    """先应用 inner，再应用 outer。"""
    a1, b1, c1, d1, e1, f1 = outer
    a2, b2, c2, d2, e2, f2 = inner
    return (
        a1 * a2 + c1 * b2,
        b1 * a2 + d1 * b2,
        a1 * c2 + c1 * d2,
        b1 * c2 + d1 * d2,
        a1 * e2 + c1 * f2 + e1,
        b1 * e2 + d1 * f2 + f1,
    )


def apply(matrix: Matrix, point: tuple[float, float]) -> tuple[float, float]:
    a, b, c, d, e, f = matrix
    x, y = point
    return (a * x + c * y + e, b * x + d * y + f)


def scale_factor(matrix: Matrix) -> float:
    """面积比例开方，用于圆半径等各向同性缩放量。"""
    a, b, c, d, _, _ = matrix
    determinant = abs(a * d - b * c)
    return math.sqrt(determinant) if determinant > 0 else 1.0


def rotation_of(matrix: Matrix) -> float:
    a, b, _, _, _, _ = matrix
    return math.degrees(math.atan2(b, a))


def ocs_matrix(extrusion: tuple[float, float, float] | None) -> tuple[Matrix, bool]:
    """外参基向量矩阵；返回 (矩阵, 是否忽略了 Z 分量)。

    法向为 ±Z 时基向量为恒等（法向 −Z 时 X 轴镜像），与手绘平面图一致。
    """
    if not extrusion:
        return IDENTITY, False
    nx, ny, nz = extrusion
    length = math.sqrt(nx * nx + ny * ny + nz * nz)
    if length < 1e-12:
        return IDENTITY, False
    nx, ny, nz = nx / length, ny / length, nz / length
    if abs(nx) < 1e-9 and abs(ny) < 1e-9:
        if nz > 0:
            return IDENTITY, False
        # 法向 −Z：X 轴反向（右手系），平面图里表现为镜像。
        return (-1.0, 0.0, 0.0, 1.0, 0.0, 0.0), False

    # Arbitrary Axis Algorithm（AutoCAD 规范）
    if abs(nx) < 1.0 / 15.0 and abs(ny) < 1.0 / 15.0:
        ax = (0.0, 1.0, 0.0)
    else:
        ax = (0.0, 0.0, 1.0)
    # Ax = Wy × N 或 Wz × N
    axx = ax[1] * nz - ax[2] * ny
    axy = ax[2] * nx - ax[0] * nz
    axz = ax[0] * ny - ax[1] * nx
    ax_len = math.sqrt(axx * axx + axy * axy + axz * axz)
    if ax_len < 1e-12:
        return IDENTITY, True
    axx, axy, axz = axx / ax_len, axy / ax_len, axz / ax_len
    # Ay = N × Ax
    ayx = ny * axz - nz * axy
    ayy = nz * axx - nx * axz
    ayz = nx * axy - ny * axx
    return (axx, axy, ayx, ayy, 0.0, 0.0), True


def insert_matrix(insertion, base, sx: float, sy: float, rotation: float,
                  extrusion) -> tuple[Matrix, bool]:
    """块内坐标 → 世界坐标的完整变换。"""
    ocs, dropped_z = ocs_matrix(extrusion)
    local = translate(-base[0], -base[1])
    placed = compose(rotate(rotation), compose(scale(sx, sy), local))
    moved = compose(translate(insertion[0], insertion[1]), placed)
    return compose(ocs, moved), dropped_z
