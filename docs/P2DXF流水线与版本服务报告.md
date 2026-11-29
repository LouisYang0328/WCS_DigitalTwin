# P2 DXF 流水线与版本服务 · 实施报告

版本：V1.0 · 日期：2026-11-15
对应计划：《WCS 数字孪生：CAD 建模与照片修正阶段性实施方案》第 4 节 P2（P2-01 ~ P2-10）
关口：G2 / M1 之前的服务化准备 —— "从演示脚本到可重复、可恢复、可报告错误的服务"

## 1. 结论摘要

P2 的十项任务已经形成一条可重复执行的流水线，并且**每一步都留下可审查的报告**：

```
预检（结构/单位/版本/代理对象）
   → 解析（实体/块定义/未知清单）
   → 块展开（嵌套/缩放/旋转/OCS，保留块链）
   → 清洗（退化/重复/图框，计数可核对）
   → 分类（规则 ID/尺寸/朝向/编号）
   → 质量清单（阻断项决定能否生成草稿）
   → 场景版本（不可变草稿 / 变更集 / 发布 / 回退）
```

端到端验证：`作业 succeeded → 草稿 draft-1 → 变更集 draft-2 → 发布 → Runtime 读取 yawDeg=90 → 回退 draft-1`
全部通过；阻断路径（重复编号）产生 `waiting_input`，导入接口按设计拒绝（HTTP 409）。

**仍未闭合**：真实 DXF 样本（G1 遗留）与解析超时/资源限制，见第 5 节。

## 2. 任务状态

| 编号 | 任务 | 状态 | 落地位置与验证 |
| --- | --- | --- | --- |
| P2-01 | 文件预检：真实类型、大小、哈希、图纸版本、空间、外参、代理/动态块、字体和损坏项 | 完成 | `services/model-service/precheck.py`：二进制/空/超限/截断/版本/单位/图限/代理对象/未知实体；错误码 `PRECHECK_*`；自检覆盖阻断三例 |
| P2-02 | 解析受支持线段、多段线、圆弧/圆、块/属性、文字/标注；保留来源与未知清单 | 完成 | `dxf_reader.py` 支持 LINE/LWPOLYLINE/POLYLINE(+VERTEX)/CIRCLE/ARC/TEXT/MTEXT/ATTRIB/INSERT/DIMENSION；`dxf_flatten.coverage()` 输出源/展开计数与跳过原因 |
| P2-03 | 嵌套 INSERT、缩放/旋转、OCS、单位确认、禁止重复换算 | 完成 | `dxf_geometry.py`（2×3 仿射 + 任意轴算法）、`dxf_flatten.py`（深度上限/循环检测/图层 0 继承）；数值样本 `poc-nested-blocks.dxf`（2× 缩放 + 90° 旋转 → 坐标断言） |
| P2-04 | 图框/重复线处理、容差配置、端点吸附、闭合检查；清洗前后可审查 | 部分完成 | `cleanup.py`：退化线/重复几何/图框/未闭合检查 + 计数；端点吸附与 bulge 弧段未实现 |
| P2-05 | 图层/块名/属性/编号优先的分类规则；尺寸/朝向提取、模板匹配、重复识别、未知占位 | 完成 | `mapping.py`：R1 块名→R2 货架→R3 输送→R4 堆垛机→R5 占位；主导边求尺寸、角度→yaw；重复编号加 `-DUP n` 并进质量清单 |
| P2-06 | 模板：显式 yaw、底部原点、参数边界、连接口、实例选择、机构节点 | 完成 | `templates/asrs-standard/equipment-templates.json` + `equipment-factories.js` 注册表；`validateParams` 校验缺失/越界/类型/枚举；`tests/validate-templates.cjs` 双向比对 |
| P2-07 | 上传登记、受控下载、项目校验、哈希去重、原子落盘、配额与失败清理 | 完成（P1 阶段落地） | `ModelAssetStore.cs`：白名单、sha256 去重、临时文件原子转正、DB 失败删文件、配额；`/modeling/assets`（Workbench + model:import） |
| P2-08 | 作业状态、进度、阶段报告、取消/重试、租约/心跳、重启恢复、限时限资源 | 部分完成 | `ModelJobStore.cs`：queued/running/waiting_input/cancel_requested/cancelled/succeeded/failed、attempt、租约、心跳、SKIP LOCKED 领取、迟到结果隔离；**解析超时与资源上限未做** |
| P2-09 | 场景基线/草稿、不可变版本、baseVersion、幂等键、变更集及结构/参数校验 | 完成 | `SceneVersionStore.cs`、`ChangeSetApplier.cs`、`/modeling/import·scenes·publish·changes`；同一版本重复导入拒绝、过期基线 409、幂等重放返回同一结果 |
| P2-10 | 几何与标注冲突、缺高度/型号、未知单位输出待确认 | 完成 | `quality.py`：`Q_UNIT_UNCONFIRMED / Q_MISSING_NUMBER / Q_DUPLICATE_NUMBER / Q_HEIGHT_ASSUMED / Q_PLACEHOLDER / Q_OPEN_CONTOUR / Q_MISSING_BLOCK` 等；`blocking` 驱动作业 `waiting_input` 与导入拒绝 |

## 3. 验证记录

| 检查 | 命令 | 结果 |
| --- | --- | --- |
| 后端契约/变更集 | `dotnet run --project tests/WcsGateway.Checks` | 全 PASS（新增变更集 9 条断言：白名单字段、身份字段拒绝、baseVersion 冲突、越界、类型、跨项目、基线不可变） |
| 模板定义 | `node tests/validate-templates.cjs` | PASS：JSON 与运行时注册表一致（版本/原点/边界/端口/机构节点），参数校验四类问题全覆盖 |
| 场景装配 | `node tests/validate-scene-document.cjs` | PASS：等价场景 159 对象、坐标抽样、版本降级、释放 |
| 模型服务 | `python tests/modeling/check-model-service.py` | PASS：预检阻断三例、嵌套变换数值、清洗计数、重复编号阻断 |
| 作业链路 | `node tools/modeling/run-poc.cjs` | PASS：上传→作业→Worker→校验→装配 |
| 版本与发布 | `node tools/modeling/run-publish-poc.cjs` | PASS：草稿 draft-1 → 变更集 draft-2 → 幂等重放 → 过期基线 409 → 发布 → Runtime 读取 → 回退 → published 唯一 |
| 阻断路径 | 上传重复编号图纸并跑 Worker | 作业 `waiting_input`；导入返回 409「只有成功的作业可以导入」 |

数值样本（P2-03）：`SEG` 块内 1000×400 矩形，被 `OUTER` 以 2× 缩放、90° 旋转引用，再平移到 (5000,3000)，
展开后四个角点为 `(5000,3000) (5000,5000) (4200,5000) (4200,3000)`，场景尺寸 2.0×0.8 m、`yawDeg=90`、
中心 `(4.6, -4.0)`——与手算一致，且不重复换算单位（唯一一次 0.001 m/单位）。

## 4. 契约与工程落点

* **不可变版本**：`model_scenes` 唯一键 `(project, scene, version)`；同版本重复导入直接 400，不覆盖已发布内容。
* **发布指针**：发布在单事务内把旧 `published` 降为 `archived`，任意时刻只有一个 `published`（自检断言）。
* **回退**：把旧版本重新发布即可，历史版本不删除、不改写。
* **变更集**：`baseVersion` 必须等于当前文档版本且为最新版本（`IsHead`），否则 409；身份字段（`id/kind/floor/source.*`）不可通过变更集修改；`allowedRange` 越界拒绝而不是夹取。
* **幂等**：`model_changesets` 唯一键 `(project, scene, idempotencyKey)`，重放返回原结果版本，不产生第二个草稿。
* **质量即门禁**：`quality.blocking` 存在时 Worker 报 `waiting_input`，导入接口双重拒绝，避免"部分结果标成成功"。

## 5. 未适配点与风险

| 项 | 现状 | 影响 / 后续 |
| --- | --- | --- |
| 真实 DXF | 仍为合成夹具（rack-area / nested-blocks / cleanup） | G1/G2 证据不足；需真实图纸 + 10 个控制点复核比例与分类覆盖率 |
| 解析超时与资源 | Worker 单进程顺序处理，无墙钟超时、无内存上限 | P2-08 剩余项；大图纸可能长时间占用租约，靠心跳维持但不会中止 |
| 端点吸附 / bulge | 未实现；LWPOLYLINE 的 42(bulge) 被忽略且不计数 | 圆角/圆弧段会被当作直线段；P2-04 剩余项，需在覆盖报告中显式列出 |
| OCS 深度 | 外参非 ±Z 时按任意轴算法换基但丢弃 Z 分量（平面场景） | 立体块会投影到平面；报告已标记 `droppedZ` 次数 |
| DIMENSION | 仅取文字与位置，未展开标注块几何 | 标注可作参考，不参与设备建模 |
| 发布并发 | 变更集有 head 校验；发布本身无 "expectCurrentVersion" 参数 | P3-05 增加发布前比对；当前依赖唯一 published 断言 |
| 前端消费 | Runtime 仍加载旧布局；`published` 场景尚未接入引擎 | P3-03/05；接口已按 Viewer 只读开放 |
| 清洗判断 | 只按图层名+覆盖面判定图框 | 复杂图纸需配置化规则（P2-04 后续） |

## 6. 复现步骤

```powershell
# 契约与流水线（无需数据库）
dotnet run --project tests/WcsGateway.Checks
node tests/validate-scene-document.cjs
node tests/validate-templates.cjs
python tests/modeling/check-model-service.py

# 端到端（需 MySQL + Workbench + Worker 令牌）
$env:Modeling__WorkerToken = '<本机设置的 WorkerToken>'
.\start.ps1 -SkipWebBuild
$env:MODEL_WORKER_TOKEN = '<本机设置的 WorkerToken>'
node tools/modeling/run-poc.cjs
node tools/modeling/run-publish-poc.cjs
```

> 端到端脚本会写入 `model_assets / model_jobs / model_scenes / model_changesets` 与 `data/projects/default/modeling/`；
> 本轮验证后已清理（四表归零、目录删除）。
