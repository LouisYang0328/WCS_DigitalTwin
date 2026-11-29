# P1 场景协议与技术 PoC · M0 报告

版本：V1.0 · 日期：2026-11-14
对应计划：《WCS 数字孪生：CAD 建模与照片修正阶段性实施方案》第 4 节 P1（P1-01 ~ P1-07）
关口：G1 / M0 —— "等价数据场景 + 单位/变换报告 + 风险复估" 的证据材料

## 1. 结论摘要

P1 的七项任务已在现有工程内落地，形成一条可运行的链路：

```
旧布局导出 SceneDocument ──► 加载器装配（three r149）──► 与图纸逐段对齐
DXF 夹具 ──► 资产上传 ──► 作业 ──► Python Worker ──► 服务端校验 ──► SceneDocument ──► 三维装配
```

* 契约层：SceneDocument / TemplateDefinition / DeviceBinding / ChangeSet / ValidationReport / PhotoCalibration（占位）
  六份 JSON Schema V1 + 服务端校验器 + 有效/无效样例。
* 坐标层：米制、Y-up、右手系、yaw 四元数顺序、楼层标高、CAD→场景与逆变换、控制点误差报告，前后端同一套公式。
* 身份层：稳定 ID `项目:楼层:类型:来源编号`，跨层堆垛机只实例化一次。
* 适配层：货架/输送线/堆垛机工厂统一契约（模板版本固定、原点声明、资源释放），并通过 `WcsTwin` 暴露
  `loadSceneDocument / setScenePreview / releaseSceneDocument / selectSceneObject / sceneDocumentSummary`。
* 作业层：资产/作业最小服务 + Worker 协议（领取、心跳、结果回传、取消、迟到结果隔离）。

**尚未满足 G1 的两点（不掩盖）**：① 真实 DXF 未到位，本轮 PoC 使用仓库内合成夹具；
② 引擎视图仍为两层固定几何，SceneDocument 的多层结构只在数据与加载器层面成立。

## 2. 任务状态

| 编号 | 任务 | 状态 | 证据 |
| --- | --- | --- | --- |
| P1-01 | 定义 SceneDocument / TemplateDefinition / DeviceBinding / ChangeSet / ValidationReport，照片协议占位 | 完成 | `docs/schemas/*.v1.schema.json`、`Modeling/SceneDocument.cs`、`tests/fixtures/modeling/` |
| P1-02 | 米制、Y-up、右手系、四元数顺序、楼层标高、CAD→场景与逆变换、PLC 标定分离 | 完成 | `docs/建模坐标规范.md`、`assets/js/scene/coordinates.js`、`Modeling/SceneCoordinates.cs`、Checks 坐标用例 |
| P1-03 | 稳定对象 ID、模板版本、旧布局身份迁移、跨层堆垛机单实例 | 完成 | `assets/js/scene/object-identity.js`、`Modeling/ObjectIdentity.cs`、`templates/asrs-standard/scene.json` |
| P1-04 | 工厂包装 + 正式加载/预览/选中/版本切换命令 + 资源释放 | 完成（UI 入口留给 P3） | `assets/js/scene/equipment-factories.js`、`scene-document-loader.js`、`assets/js/twin-scene.js` 命令桥 |
| P1-05 | 资产/作业 ID、输入输出清单、状态契约、最小 Worker 调用 | 完成 | `Api/ModelingEndpoints.cs`、`Modeling/ModelAssetStore.cs`、`Modeling/ModelJobStore.cs`、`services/model-service/` |
| P1-06 | 真实 DXF 的一个货架区/输送区 → 初模 | 部分完成（合成夹具替代真实图纸） | `tests/fixtures/modeling/poc-rack-area.dxf`、`tools/modeling/run-poc.cjs` |
| P1-07 | 对照旧场景验证选中/报警/动态节点/楼层/遥测，记录未适配点 | 部分完成 | 等价场景装配回归；报警/遥测仍走旧引擎（未改） |

## 3. 验证记录

| 检查 | 命令 | 结果 |
| --- | --- | --- |
| 后端契约与坐标 | `dotnet run --project tests/WcsGateway.Checks` | 全 PASS（新增 20+ 断言：Schema 校验、重复/跨层重复、坐标逆变换、控制点三态、身份规则、等价文档） |
| 场景装配 | `node tests/validate-scene-document.cjs` | PASS：159 对象（152 输送/2 货架/5 跨层堆垛机）、坐标抽样与旧投影一致、版本不符降级、卸载释放 |
| 等价文档同步 | `node tools/modeling/build-scene-document.cjs --check` | PASS：`scene.json` 与 `layout.js` 一致 |
| 模型服务 | `python tests/modeling/check-model-service.py` | PASS：9 实体解析、单位折算、Y 翻转、稳定 ID、假定值、告警与不支持实体 |
| 端到端 | `MODEL_WORKER_TOKEN=… node tools/modeling/run-poc.cjs` | PASS：上传 → 作业 → Worker → 校验 pass → 场景 6 对象 → 装配 6 对象 0 占位 → 选中成功 |
| 权限边界 | curl 实测 | viewer 读取 403；engineer 读取 200、上传 201；匿名调用 Worker 领取 404 |
| 非法场景拒绝 | 提交重复 ID 场景 | 作业置 `failed`，`validation.status=fail`，错误码 `SCENE_DUPLICATE`、`SCENE_POINT`，不写草稿 |
| 取消与迟到结果 | 领取后取消再回传成功 | 作业保持 `cancelled`，`discarded=true`，输出只作诊断 |
| 构建 | `dotnet build` / `npm run build` | 0 警告 0 错误 / 构建通过 |

> 上述端到端与权限检查需要本机 MySQL、Workbench 模式与 `Modeling:WorkerToken`；测试产生的资产、作业与临时账号已清理
>（`model_jobs`/`model_assets` 归零、`data/projects/default/modeling/` 删除、`p1viewer`/`p1engineer` 删除）。

## 4. 与旧场景的等价性

* 对象数量：1F 96 + 2F 56 = 152 段输送线，与图纸编号（含 1F 缺失 1005/1030/1052/1098）逐一对应。
* 坐标：抽样 `1028`（1F）、`2028`（2F）、`1074`（1F 转接）与 `planX/planZ` 旧投影误差 < 1e-3 m。
* 跨层机构：5 台堆垛机 ID 为 `default:*:crane:TC01..05`，只出现一次，楼层位为 `*`。
* 楼层：1F 标高 0、2F 标高 10m（等于货架高度），与引擎 `F.group.position.y` 一致。
* 模板版本：`conveyor@1.0.0`、`rack@1.0.0`、`crane@1.0.0`，加载器逐项校验，版本不符降级为占位并告警。

## 5. 未适配点与已知偏差

| 项 | 现状 | 影响 / 后续 |
| --- | --- | --- |
| 真实 DXF | P0 样本未到位，本轮用 1449 字节合成夹具（6 个对象、含 1 个不支持实体） | 不构成现场精度结论；G1 需用真实图纸重跑 P1-06 并补 10 个控制点 |
| 引擎楼层数 | `twin-scene.js` 的 `FLOOR_DEFS` 仍固定 1F/2F | SceneDocument 与加载器支持任意层，但视图仍两层；N 层改造属 P6/独立排期 |
| 模板完整度 | 只包装几何工厂；参数边界、端口、LOD、选择映射未进模板定义 | P2-06 补齐 `TemplateDefinition.ports/dynamicNodes/resources` |
| 预览入口 | 命令已挂到 `WcsTwin`，Web 端无按钮 | P3-01/03 建模工作台接入；隐藏建模面板不会自动恢复运行场景（由 `state.preview` 显式控制） |
| 报警/遥测 | 预览对象不接 S7，运行场景动画不受影响 | 绑定与回归属 P3-04/P3-07；预览页必须显示"未绑定"而不是虚构遥测 |
| DXF 解析 | 支持 LINE/LWPOLYLINE/CIRCLE/ARC/TEXT/MTEXT/INSERT；嵌套块不展开、OCS 未处理 | P2-02/03；未知实体已显式计入告警 |
| 场景持久化 | 场景文档随作业输出保存（`output_json`），无草稿版本表与发布指针 | P2-09/P3-05 |
| 照片 | 仅 Schema 占位（`photo-calibration.v1`） | P4 |

## 6. 复现步骤

```powershell
# 1) 契约与坐标
dotnet run --project tests/WcsGateway.Checks
node tests/validate-scene-document.cjs
node tools/modeling/build-scene-document.cjs --check
python tests/modeling/check-model-service.py

# 2) 端到端（需 MySQL + Workbench + Worker 令牌）
$env:Modeling__WorkerToken = '<本机设置的 WorkerToken>'
.\start.ps1 -SkipWebBuild
$env:MODEL_WORKER_TOKEN = '<本机设置的 WorkerToken>'
node tools/modeling/run-poc.cjs
```

## 7. 下一步（P2 入口）

1. 用真实 DXF 替换夹具，冻结 `cadScale`、原点与 10 个控制点，补齐 5mm 数值证据。
2. 资产/作业服务扩展：预检报告、实体覆盖报告、作业恢复与限时（P2-01/02/08）。
3. 场景草稿版本表、`baseVersion` 与幂等键（P2-09），为 P3 发布/回退做前提。
4. 模板定义补齐参数边界与端口，替换文档里的"假定高度"。
