# 模型服务（P1 最小 Worker）

CAD/照片重计算的独立进程。首期只做一件事：把 DXF 解析成 SceneDocument 并回传，
但状态机、租约与失败语义按最终形态实现，后续加照片/几何任务不需要重做作业层。

## 依赖

Python 3.10+，仅标准库（`urllib`、`json`、`tempfile`），无第三方包。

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
| `worker.py` | 领取→下载→解析→回传；`--once` 便于 PoC 与 CI |

明确不做（属 P2/P4）：嵌套块展开、OCS、单位二次确认、图框/重复线清洗、照片配准、AI 提案。

## 自检

```powershell
python tests/modeling/check-model-service.py
```

该脚本只依赖仓库内的 DXF 夹具，不连网关与数据库。
