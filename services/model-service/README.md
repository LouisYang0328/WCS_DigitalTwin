# 模型服务 Worker

CAD 和照片任务在独立进程运行。Worker 将 DXF 转换为 SceneDocument，也根据工作台提交的照片锚点求解相机参数。

## 依赖

Python 3.10+。DXF 作业只使用标准库。照片配准需要安装 NumPy、SciPy 和 Pillow。

```powershell
python -m pip install -r services/model-service/requirements.txt
```

## 运行

```powershell
$env:WCS_GATEWAY_URL   = 'http://127.0.0.1:5080'
$env:MODEL_WORKER_TOKEN = '<与网关 Modeling:WorkerToken 相同的令牌>'
$env:MODEL_WORKER_NAME  = 'model-worker-1'
python services/model-service/worker.py          # 常驻轮询
python services/model-service/worker.py --once    # 领一个作业后退出（PoC/CI）
```

网关侧配置（`appsettings.json` 的 `Modeling` 节，或用环境变量 `Modeling__WorkerToken` 覆盖）：
`WorkerToken` 未配置时 Worker 端点整组 404，不会暴露入口。

## 作业协议

| 方向 | 接口 | 说明 |
| --- | --- | --- |
| 领取 | `POST /api/modeling/worker/claim` `{worker}` | 返回一条 queued（或租约过期）的作业；无作业返回 204 |
| 心跳 | `POST /api/modeling/worker/jobs/{id}/heartbeat` | 续租；不续租会被其他 Worker 重新领取 |
| 下载 | `GET /api/modeling/worker/assets/{id}?project=` | 受令牌保护的资产下载 |
| 回传 | `POST /api/modeling/worker/jobs/{id}/result` | `{worker,status,progress,stage,output,error}` |

所有请求必须带 `X-Model-Worker-Token`。

结果回传的语义：

* `output.sceneDocument` 存在时，网关用 `SceneDocumentValidator` 校验；失败则作业置 `failed`，
  错误码 `SCENE_VALIDATION_FAILED` 并附完整校验报告；
* 作业已被取消时（`cancel_requested`），结果只登记诊断，最终状态为 `cancelled`，不会被"晚到"改成功；
* Worker 侧任何异常都要转成 `failed` 回传，不能静默退出（否则只能等租约过期重试）。

## 解析实现

| 文件 | 职责 |
| --- | --- |
| `dxf_reader.py` | ASCII DXF 组码解析：HEADER($INSUNITS)/BLOCKS/ENTITIES；支持 LINE、LWPOLYLINE、CIRCLE、ARC、TEXT、MTEXT、INSERT；未知实体计数不丢 |
| `scene_builder.py` | 分类与建模：图层关键字→货架/输送，块名 `TC\d+`→堆垛机，附近四位编号→来源编号；缺编号用句柄并告警；高度标记为假定值 |
| `worker.py` | 领取作业、下载资产、执行并回传结果。`--once` 便于 PoC 与 CI |
| `photo/calibrate.py` | 核对照片方向与显示尺寸、求解相机、验证独立锚点并计算误差 |

## 照片配准

`photo.calibrate` 读取 `photoAssetId`、`sceneId`、`sceneVersion`、`image`、`solvePoints`、`validatePoints` 和 `tolerance`。单点包含来自照片左上原点的 `pixel:[u,v]` 与场景米制坐标 `world:[x,y,z]`。工作台提交 `image.pixelSpace` 为 `exif-oriented` 以及对应的照片宽高。Worker 读取 JPEG/PNG 元数据核对显示尺寸。至少使用六个空间分散的求解点，独立验证点须使用另外一组对应关系。相机投影适用无畸变或已校正照片。

`tolerance` 支持 `minAnchorCount`、`minValidationCount`、`maxMedianPx`、`maxP95Px` 和 `referenceWidth`。设置参考宽度时，门槛使用等比折算后的像素值。结果同时记录原尺寸及参考宽度的重投影误差、逐点结果、相机和照片元数据。`rayMedianMm` 表示世界点到相应视线的横向残差。

`camera.pose.convention` 为 `opencv-world-to-camera`。行主序 `rotation`、`translation` 满足 `Xcamera = R·Xworld + t`，`center = -Rᵀ·t`。`camera.intrinsics` 包含 `fx`、`fy`、`cx`、`cy`、`skew` 和对应照片的宽高。同视角渲染须使用原始像素空间的内参。

## 自检

```powershell
python tests/modeling/check-model-service.py
python tests/modeling/check-photo-calibration.py
```

自检使用仓库内的 DXF 夹具与合成相机，不连接网关或数据库。
