# P4–P6 照片标定、AI 提案与性能基线 · 实施报告

版本：V1.0 · 日期：2026-11-15
对应计划：《WCS 数字孪生：CAD 建模与照片修正阶段性实施方案》第 4 节 P4 / P5 / P6

## 1. 结论摘要

| 阶段 | 结论 | 说明 |
| --- | --- | --- |
| P4 照片标定 | **链路完成，精度未现场验证** | 求解器、误差口径、落库与接口可用；合成数据证明算法正确，真实现场精度必须用实拍照片 + 独立控制点复核 |
| P5 AI 提案 | **管线完成，默认离线** | 提案只进待审批；字段白名单/范围校验与人工变更一致；配置 DeepSeek 密钥后才调用外部模型 |
| P6 性能基线 | **完成（Node 装配口径）** | 5000 对象装配 0.98s（0.20ms/对象），但 3550 万三角面 → 需要 LOD/分场景；浏览器帧率需另测 |
| P7 现场试运行 | **未做** | 需要设备、现场窗口与运维配合，代码无法替代 |
| P8 MVP 后扩展 | **未做** | 文档本身定义为"另行立项" |

## 2. P4：照片标定

### 2.1 实现

* 求解器：`services/model-service/photo/calibrate.py`
  * Hartley 归一化 + DLT 求投影矩阵；
  * `scipy.linalg.rq` 分解出 K/R/t（平移用未归一化 K 反解，避免尺度被 1/λ 缩放）；
  * 用"点在相机前方"确定齐次整体符号，再以最小二乘优化 11 个投影参数；
  * 误差只在**独立验证点**上统计：中位 ≤2px、P95 ≤4px 且 ≥4 点为 `pass`；
    无验证点为 `unverified`（不能当通过）；`E2` 还要求 ≥8 验证点且世界误差 ≤20mm。
* 作业接入：`photo.calibrate` 由 Worker 计算，产出 `calibration`；工作台「照片标定」页签上传照片、填控制点、求解、保存。
* 落库：`photo_calibrations` 绑定 `(project, scene, scene_version)`；`SaveAsync` 拒绝"pass 但 E0"的自相矛盾结果。
* 接口：`POST /modeling/photo-calibrations`（model:edit + Workbench）、`GET`（model:import）。

### 2.2 验证（合成相机，非现场精度）

`python tests/modeling/check-photo-calibration.py`：

| 场景 | 结果 |
| --- | --- |
| 无噪声 10 求解点 / 10 验证点 | pass，E2，重投影 0px，相机中心复现误差 <1e-3 |
| 求解点加 0.4px 高斯噪声 | pass，E2，中位 0.14px，世界误差 0.8mm |
| 求解点加 3px 噪声 | fail，E0（如实判失败，不虚报） |
| 无验证点 | unverified / E0 |
| 控制点 5 组 | 直接报错，提示至少 6 组 |

端到端（`tools/modeling/run-photo-ai-poc.cjs`）：照片上传 → 标定作业 → 输出校验 → 保存标定 → 列表可查，全部通过。

### 2.3 未完成 / 风险

* **真实照片与相机内参**：本环境没有现场照片，无法产出"5mm/2px"的现场证据；P4 退出条件未闭合。
* 畸变：当前只支持 `distortion=none`；需标定板数据后才能引入 Brown-Conrady 系数。
* 同视角叠加与人工修正界面（P4 的"对比/修正"部分）尚未实现；当前只有标定数值与历史列表。
* 图像 EXIF/方向、缩放裁剪后的 K 更新只做了契约字段，没有解析器。

## 3. P5：AI 提案

### 3.1 实现

* `IAiProposalProvider` 两个实现：
  * `HeuristicProposalProvider`（默认）：只做"朝向接近 90° 整数倍时吸附"，规则可解释、无外部依赖；
  * `DeepSeekProposalProvider`：OpenAI 兼容接口，提示词只发送对象 ID/类型/尺寸/朝向/假定值（最多 200 个对象），不发送文件路径与密钥；返回必须能通过变更集校验。
* 安全边界：AI 只能产生**待审批**变更集；批准后才走与人工变更完全相同的"应用 → 校验 → 新版本"路径；同一提案只能批准一次。
* 配置：`appsettings.json` 的 `Ai` 节点（`Enabled/ApiKey/Model/TimeoutSeconds/MaxChanges`），未配置密钥时自动使用离线启发式。
* 接口：`POST/GET /modeling/ai/proposals`、`POST /{id}/approve`、`POST /{id}/reject`。

### 3.2 验证

端到端：基础版本含 `yawDeg=0.7°` 的输送段 → 生成提案（heuristic 建议 0.7→0）→ 未批准前版本数不变 → 批准生成 `draft-N` 且 `yawDeg=0` → 重复批准返回 409。

### 3.3 未完成 / 风险

* 未配置 DeepSeek 密钥，外部模型路径**未做真实调用验证**；只有编译与代码路径审查。
* 提示词注入、越权字段、幻觉数值：已用字段白名单 + 范围校验兜底，但没有对抗样本回归集。
* 照片误差驱动的提案（P5 的"照片修正提案"）尚未串起来——求解器已给出误差，但提案器还不会消费它。

## 4. P6：性能与规模

`node tools/modeling/benchmark-scene.cjs`（Node 24 / 本机）：

| 对象数 | 装配耗时 | ms/对象 | 三角面 | InstancedMesh | 备注 |
| --- | --- | --- | --- | --- | --- |
| 500 | 140 ms | 0.279 | 355 万 | 13 | 基准 |
| 1000 | 216 ms | 0.216 | 710 万 | 13 | 线性 |
| 5000 | 980 ms | 0.196 | 3550 万 | 13 | 脚本判定 WARN（>2000 万面） |

结论：**装配不是瓶颈，几何面数才是**。输送段模板每段约 7000 面，5000 段即 3500 万面，
浏览器端必须靠 LOD（引擎已有 `detailTier`）、按库区分场景或降低细节模板；这一点已写进
`benchmark-scene.cjs` 的告警与后续 P6 待办。

## 5. 复现命令

```powershell
python tests/modeling/check-photo-calibration.py
node tools/modeling/benchmark-scene.cjs

# 端到端（需网关 + MySQL + Worker 令牌）
$env:Modeling__WorkerToken = '<本机设置的 WorkerToken>'
.\start.ps1 -SkipWebBuild
$env:MODEL_WORKER_TOKEN = '<本机设置的 WorkerToken>'
node tools/modeling/run-photo-ai-poc.cjs
```

测试数据（`photo_calibrations`、`ai_proposals`、`model_scenes` 等）已在本轮验证后清理。
