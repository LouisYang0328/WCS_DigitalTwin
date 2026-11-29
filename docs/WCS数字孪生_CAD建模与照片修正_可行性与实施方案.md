# WCS 数字孪生：CAD 建模、现场照片修正与 DeepSeek/MCP 实施方案

- 版本：V1.0（可行性与实施规划）
- 编写日期：2026-11-14
- 现有 WCS 工程：`D:\AI工具\codex\WCS数字孪生`
- 参考工程：`D:\AI学习\github项目\3D-Everything`，提交 `31b2dc9`
本次工作：只读分析两个工程、核对官方技术资料并编写方案；未修改 WCS 工程、运行现场设备或调用付费模型 API。

## 1. 可行性结论

**总体可行。建议在现有 WCS 上增加“建模工作台”，以 CAD 提供布局和尺寸基础，以现场照片提供外观及几何修正证据，通过 MCP 调用确定性建模工具，由 DeepSeek 辅助理解、分类和生成修改建议。**

该目标需要新增 CAD 解析、场景数据协议、任务服务、照片配准和版本管理。`3d-model-anything` 提供了可借鉴的重建和照片比对方法，并非现成的 CAD 自动建模系统。它的 [README](D:/AI学习/github项目/3D-Everything/README.md:11) 也明确描述为迭代重建流程。

| 目标 | 判断 | 建议落地方式 | 必须满足的条件 |
| --- | --- | --- | --- |
| 上传二维 CAD 生成三维初模 | 可行，适合首期 | 解析几何、图层、块与设备编号，匹配参数化工业模型 | 图纸单位明确；缺失高度和设备型号可补录 |
| 上传现场照片修正颜色、材质、标识、可见附件 | 可行 | 视觉识别提出候选修改，结合模板参数与人工确认 | 照片清晰，能够对应到场景对象 |
| 上传照片修正设备尺寸、位置和朝向 | 有条件可行 | 先标定相机、建立锚点和比例，再做受约束参数优化 | 已知尺寸或实测控制点；必要时多视角/深度数据 |
| 任意单张照片自动恢复全部精确三维结构 | 不能作为产品承诺 | 输出可见部分的观察、疑点和待补采信息 | 单图不能可靠补齐遮挡、背面和绝对尺度 |
| MCP 外接 DeepSeek API 辅助建模 | 可行 | 后端 AI Host 同时连接模型 API 与 MCP 工具服务 | 实现工具调用循环、参数校验和草稿版本控制 |
| 导入后继续使用 WCS 状态、动画和设备点选 | 可行 | 保留业务设备身份和现有遥测链路，由场景适配器绑定 | 模型 ID、设备编号、网关连接 ID 分开管理 |

建议首期产品表述为：**“上传 CAD 生成可编辑初模；上传照片辅助校正；确认后发布到数字孪生。”**

## 2. 已核实的现有工程条件

### 2.1 现有 WCS 的实际技术栈

以下依据来自工程源码，不以早期设计文档中的计划功能作为已实现能力。

| 模块 | 当前实现 | 依据与接入意义 |
| --- | --- | --- |
| 前端 | Vue 3.5、Vue Router、Vite 6 | [web/package.json](D:/AI工具/codex/WCS数字孪生/web/package.json:11)，可直接增加建模页面和面板 |
| 三维引擎 | 全局加载的 Three.js r149 | [load-engine.js](D:/AI工具/codex/WCS数字孪生/web/src/engine/load-engine.js:3)、[twin-scene.js](D:/AI工具/codex/WCS数字孪生/assets/js/twin-scene.js:3) |
| 界面与引擎通信 | `WcsTwin` 状态发布和命令桥 | [store/twin.js](D:/AI工具/codex/WCS数字孪生/web/src/store/twin.js:52)，适合作为场景加载、选中和草稿预览入口 |
| 后端 | ASP.NET Core，目标框架 .NET 8 | [WcsGateway.csproj](D:/AI工具/codex/WCS数字孪生/backend/WcsGateway/WcsGateway.csproj:1) |
| 数据及工业通信依赖 | MySQL、S7netplus、FluentModbus | [WcsGateway.csproj](D:/AI工具/codex/WCS数字孪生/backend/WcsGateway/WcsGateway.csproj:14)；依赖存在不代表每类工业协议都已完成现场接入 |
| 当前遥测 | HTTP API 轮询，前端约每 1000ms 请求 | [twin-scene.js](D:/AI工具/codex/WCS数字孪生/assets/js/twin-scene.js:1066)、[定时入口](D:/AI工具/codex/WCS数字孪生/assets/js/twin-scene.js:2680)；本次导入能力不依赖先改造为 SignalR |
| 工业模型 | 已有货架、堆垛机、输送线、托盘等参数化模型 | [equipment 目录入口](D:/AI工具/codex/WCS数字孪生/web/src/engine/load-engine.js:7)，比参考工程的办公室物体更适合本需求 |
| 权限与项目 | 已有角色权限、项目能力、Workbench/Runtime 模式 | [ProjectEndpoints.cs](D:/AI工具/codex/WCS数字孪生/backend/WcsGateway/Api/ProjectEndpoints.cs:44)、[WorkbenchGate.cs](D:/AI工具/codex/WCS数字孪生/backend/WcsGateway/Api/WorkbenchGate.cs:11) |

### 2.2 参考工程可复用的部分

| 能力 | 现状 | 本方案用法 |
| --- | --- | --- |
| 米制坐标、房间与照片变换管理 | 已有方法和转换脚本 | 借鉴坐标约定和证据追溯方式 |
| RoomPlan / 扫描数据转换 | 可处理指定格式的扫描数据 | 作为未来 LiDAR/现场扫描输入分支，不承担 CAD 解析 |
| 同相机视角渲染及图片拼接 | 已有 | 移植“现场照片—对应相机渲染—差异复核”流程 |
| 墙体、开口参数化 | 已有 | 按需移植厂房墙体、门窗构建思路 |
| 静态合批、按需渲染等 | 已有参考实现 | 结合 WCS 已有实例化模型做性能优化 |
| CAD 上传、DWG/DXF 解析、生产任务后台 | 未发现现成实现 | 新增 |
| 普通照片位姿估计、自动差异求解 | 未发现现成实现 | 新增；原比对脚本只截图和拼接，不自动评价相似度 |
| MCP、DeepSeek 对接 | 未发现现成实现 | 新增 |

主要依据：[运行时类型](D:/AI学习/github项目/3D-Everything/packages/room-runtime/types.ts:7)、[静态房间注册](D:/AI学习/github项目/3D-Everything/demos/index.ts:2)、[scan-to-threejs 技能](D:/AI学习/github项目/3D-Everything/.agents/skills/scan-to-threejs/SKILL.md:29)。

### 2.3 必须提前处理的适配问题

1. **Three.js 版本不同。** 参考工程依赖 `three ^0.186.0`，WCS 是 r149。首期保留 WCS 引擎，移植数据处理和比对方法；不把两个版本的 `Group`、材质和后处理对象混入同一场景。引擎升级作为独立兼容性任务。
2. **当前布局含像素坐标。** [conveyor-layout.js](D:/AI工具/codex/WCS数字孪生/assets/conveyor-layout.js:1) 来自图纸显示坐标；[PLAN_SCALE 与 planX/planZ](D:/AI工具/codex/WCS数字孪生/assets/js/twin-scene.js:15) 含手工标定和分段映射。新 CAD 导入应直接输出米制世界坐标，绕过旧像素换算。
3. **现有模板有适用范围。** 输送线目前按宽深推断 X/Z 朝向，斜向段需要显式 `yaw`；货架按规则跨数和层数构建，不规则跨度、不同层高需扩展模板。依据：[conveyor-model.js](D:/AI工具/codex/WCS数字孪生/assets/js/equipment/conveyor-model.js:112)、[rack-model.js](D:/AI工具/codex/WCS数字孪生/assets/js/equipment/rack-model.js:141)。
4. **跨楼层设备不能重复生成。** 当前堆垛机已有跨层共享逻辑，新导入应按同一业务设备合并。依据：[buildSharedCranes](D:/AI工具/codex/WCS数字孪生/assets/js/twin-scene.js:490)。
5. **已有照片类型不等于完整相机标定。** 参考工程 `PhotoPose` 只有位置、方向、FOV 和宽高比；生产协议要另存原始内参、主点、畸变和配准误差。依据：[PhotoPose](D:/AI学习/github项目/3D-Everything/packages/room-runtime/types.ts:64)。

## 3. 首期范围与用户流程

### 3.1 建议首期范围

- 输入：以二维矢量 DXF 为首个确定性入口；DWG 增加有授权的转换适配器后进入同一流水线。
- 对象：厂房墙柱、规则货架、常用输送段、堆垛机；未知设备保留占位体和待确认标识。
- 场景：先完成单库区，再验证两个楼层的坐标和跨层设备复用。
- 照片：先支持对象关联、人工锚点配准、同视角对比、外观修改和有限几何修改。
- AI：图层/块语义建议、现场图片理解、差异说明、受约束变更提案。
- 发布：草稿、版本差异、确认发布、回退；运行场景继续使用已有 WCS 遥测。

IFC/STEP、任意图纸自动理解、大范围摄影测量和无人工参与的精确复原作为后续扩展，不计入首期承诺。

### 3.2 预期用户流程

1. 选择 WCS 项目与库区，上传 CAD，查看解析进度和异常清单。
2. 系统展示二维底图，提示确认单位、坐标原点、楼层和图层映射。
3. 自动识别设备候选并匹配现有模型；工程师补齐高度、型号和不确定项。
4. 生成三维草稿，支持与 CAD 叠加、点选、测距和参数编辑。
5. 绑定设备编号与网关设备，检查未绑定、重复编号和跨层重复设备。
6. 上传照片，选定设备或区域，完成锚点/相机对齐。
7. 查看现场照片与模型同视角对比；AI 提出带证据的修正建议。
8. 工程师逐项接受、修改或拒绝建议，系统生成新草稿版本。
9. 对比发布前后变化，确认发布到运行视图；必要时回退到上一版本。

## 4. 推荐架构

```mermaid
flowchart TB
    UI[现有 Vue 建模工作台] --> API[现有 ASP.NET Core 网关<br/>鉴权与项目上下文]
    API --> JOB[建模作业与版本服务]
    JOB --> STORE[MySQL 元数据<br/>受保护的 CAD/照片/场景文件存储]
    JOB --> CAD[CAD Worker<br/>DXF解析 / 授权DWG转换 / 语义映射]
    JOB --> PHOTO[照片 Worker<br/>标定配准 / 证据分析 / 同视角渲染]
    CAD --> SCENE[SceneDocument<br/>模板参数 / 坐标 / 来源 / 版本]
    PHOTO --> PATCH[变更提案与约束校验]
    PATCH --> SCENE
    SCENE --> ADAPTER[WCS r149 场景适配器]
    ADAPTER --> TWIN[现有三维视图与工业模型工厂]
    UI --> HOST[服务端 AI Host]
    HOST --> MODEL[DeepSeek API<br/>文字 / Vision / Function Calls]
    HOST --> CLIENT[MCP Client]
    CLIENT --> MCP[MCP 工具服务]
    MCP --> JOB
    TELEMETRY[现有 S7 只读网关及遥测 API] --> TWIN
```

### 4.1 各组件职责

| 组件 | 推荐实现 | 主要职责 |
| --- | --- | --- |
| WCS 页面 | 现有 Vue 工程扩展 | 上传、底图审查、参数编辑、照片证据、版本差异 |
| 业务 API | 现有 ASP.NET Core 网关扩展建模域 | 身份、项目隔离、文件登记、作业、草稿、绑定、发布 |
| CAD/照片服务 | 独立 Python 服务与 Worker，依赖版本锁定 | ezdxf、几何处理、OpenCV、可选 Open3D；重任务不进入 S7 轮询线程 |
| AI Host | 独立服务端模块，首期可与 Python 服务同仓库部署 | 模型适配、MCP 客户端、工具调用循环、预算和记录 |
| MCP Server | 复用建模业务接口的薄适配层 | 暴露有限、可验证的 CAD/场景/照片工具；不复制业务规则 |
| 渲染适配器 | 兼容现有 r149 的 JavaScript 模块 | 将纯数据场景映射到已有工业模型工厂 |
| 证据渲染 | 同版本 WCS 页面 + 无头浏览器任务 | 输出对应相机的截图、轮廓和对象 ID 图；避免预览与运行视图不一致 |
| 存储 | 现有 MySQL + 本地受保护目录，后续可换对象存储 | 原始文件不可变；数据库存索引、状态、版本、哈希和绑定 |

PoC 可用数据库作业表和单 Worker；实际并发、失败恢复需要增加租约/心跳机制。确认负载后再引入专门消息队列，不为首个导入闭环预先堆叠基础设施。

## 5. 场景协议、坐标和版本

### 5.1 新增纯数据 SceneDocument

参考工程的 `BuiltRoom` 包含 Three.js 对象和函数，不适合通过 HTTP/MCP 直接交换。生产系统应保存独立的场景数据，再由前端实例化模型。

以下是拟定结构示例，所有编号和尺寸均为示例，不代表当前现场数据：

```json
{
  "schemaVersion": "1.0",
  "projectCode": "P001",
  "sceneId": "warehouse-a",
  "version": 1,
  "coordinateSystem": {
    "unit": "m",
    "upAxis": "Y",
    "handedness": "right",
    "calibrationId": "calibration-001"
  },
  "objects": [
    {
      "id": "node-rack-a01",
      "floorId": "F1",
      "kind": "rack",
      "templateId": "wcs-rack",
      "templateVersion": "1.0",
      "transform": {
        "positionM": [12.0, 0.0, 8.0],
        "rotationQuaternion": [0.0, 0.0, 0.0, 1.0],
        "scale": [1.0, 1.0, 1.0]
      },
      "params": { "bays": 10, "levels": 5, "bayWidthM": 1.4, "depthM": 1.2, "heightM": 8.0 },
      "businessRef": { "equipmentCode": "RACK-A01" },
      "sourceRefs": [{ "assetId": "cad-001", "entityHandles": ["A12"], "layer": "RACK" }],
      "parameterEvidence": {
        "heightM": { "source": "user_confirmed", "evidenceId": "review-001" }
      }
    }
  ]
}
```

需要另行定义 `TemplateDefinition`、`DeviceBinding`、`PhotoCalibration`、`PhotoObservation`、`ChangeSet` 和 `ValidationReport`。

关键约定：

- `id` 是稳定场景身份；设备名称、CAD handle、数组下标、Three.js 内部 ID 都不能替代它。
- 业务设备编号、网关设备 ID、PLC 来源编号/点位各有独立字段和绑定记录。
- 尺寸使用米，角度字段明确单位，四元数固定 `[x,y,z,w]`；矩阵约定统一为列主序并写入协议。
- 参数来源标明 `drawing / measured / user_confirmed / inferred / assumed`；模型给出的置信提示不是经标定的准确率。
- GLB 可作为模型资产和展示缓存，SceneDocument、模板参数及业务绑定仍是可编辑的业务真源。
- 动画运行状态不写回静态建模版本；运行坐标由“已标定设备基座变换 × 实时机构变换”组合。

### 5.2 坐标处理规则

| 坐标来源 | 必须保存的信息 | 处理方式 |
| --- | --- | --- |
| CAD | 原单位、WCS/UCS/OCS、块嵌套变换、原点、轴向 | 解析后归一到米制场景；保存 `T_scene_from_cad` 与逆变换 |
| 每层图纸 | 对应楼层、标高、控制点和配准结果 | 应用一次楼层变换；禁止重复叠加楼层高度 |
| 原有像素布局 | 像素尺度、手工偏移、历史设备身份 | 仅用于旧场景迁移和对照；不作为新 CAD 的尺度真值 |
| 普通照片 | 图像尺寸、EXIF 方向、相机内参、畸变、估计位姿 | 不知道的字段保持未知，不能用默认相机伪装为已标定 |
| ARKit/LiDAR | session/room/house 变换、深度单位、相机内参 | 校验后对齐到同一场景坐标 |
| PLC 运动值 | 零点、比例、正负方向、机构轴、有效范围 | 独立设备标定；不能直接套用照片或 CAD 的局部偏移 |

若源 CAD 为标准 Z-up 右手系，可采用 `(x,y,z) → (x,z,-y)` 的轴向映射，再组合尺度、原点和平面旋转；最终以实际图纸坐标约定和控制点验证。CAD 文档中的 WCS 指世界坐标系，与仓储控制系统 WCS 是两个概念。

DXF 的数值本身不附带逐点单位，应结合 `$INSUNITS`、块单位、INSERT 缩放和已知尺寸确认；避免对已有块缩放再次重复换算。依据：[ezdxf 单位说明](https://ezdxf.readthedocs.io/en/stable/concepts/units.html)。

### 5.3 草稿、发布与修正保护

- CAD 基线、现场修订层和发布版本分开保存。
- 每次修改携带 `baseVersion`，版本不匹配时返回冲突并重新对比。
- 再导入新版 CAD 时，先按稳定实体、设备编号和几何邻近生成匹配候选，不自动覆盖已确认的现场修正；CAD handle 不保证跨所有文件版本稳定。
- 对象合并、拆分、删除要显式处理设备绑定；删除仍绑定的设备需要在审查界面解决。
- 发布仅切换到完整验证的版本；回退复用旧版本数据，不重新让模型生成一次。

## 6. CAD 自动建模流水线

### 6.1 输入格式策略

| 输入 | 建议处理 | 阶段 |
| --- | --- | --- |
| 二维 DXF | ezdxf 解析，进入统一几何和语义处理 | 首期 |
| 二维 DWG | 获授权的转换 SDK/服务输出 DXF，再走统一流水线 | 明确授权和测试样本后接入 |
| 三维 DWG / 含 ACIS 的 DXF | 专门 CAD 内核或 SDK 解析、网格化 | 后续，不能由二维解析能力替代 |
| IFC | IfcOpenShell 提取几何、放置、构件身份和属性 | 后续独立适配器 |
| STEP | OCCT STEP/XDE 导入装配、名称、颜色并网格化 | 后续，主要用于设备资产库 |
| PDF、扫描图、CAD 截图 | 矢量提取或 OCR/图像识别的独立通道 | 后续，单独设精度和人工校核标准 |

ezdxf 是 DXF 接口，并不是 CAD 内核或 DWG 通用转换器。依据：[ezdxf 官方介绍](https://ezdxf.readthedocs.io/en/stable/introduction.html)。IFC 与 STEP 分支分别参考 [IfcOpenShell](https://docs.ifcopenshell.org/ifcopenshell-python/geometry_processing.html) 和 [OCCT STEP/XDE](https://occt3d.com/dev/doc/overview/html/occt_user_guides__step.html)。

**DWG 商用转换要先落实授权。** ODA 官方 FAQ 对非会员使用 Viewer/File Converter 限定为非商业应用，不能把免费下载的程序直接作为商业 WCS 服务端默认方案。可选有相应部署授权的 ODA SDK；允许图纸上云时，也可评估 Autodesk APS AutoCAD Automation。首期可要求上游直接导出 DXF，先验证核心价值。依据：[ODA 官方 FAQ](https://www.opendesign.com/faq/question/what-are-oda-viewer-and-oda-file-converter)、[Autodesk Automation](https://aps.autodesk.com/automation-apis)。

### 6.2 处理步骤

| 步骤 | 主要工作 | 输出及异常处理 |
| --- | --- | --- |
| 1. 文件登记 | 校验真实文件类型、大小、版本和哈希；记录所属项目 | 原始文件不可变；重复上传可复用结果 |
| 2. 图纸预检 | 区分模型空间/图纸空间；检查外参、代理对象、动态块、字体和损坏实体 | 预检报告；缺失内容列明，不静默丢弃 |
| 3. 实体解析 | 处理线、多段线、圆弧、圆、块/属性、文字、标注；展开嵌套变换和 OCS | 统一二维/三维几何；保留原实体来源 |
| 4. 单位和坐标确认 | 元数据检查、已知尺寸核对、楼层和轴向对齐 | 已确认变换；尺度无法确定时阻止精确建模并提示补录 |
| 5. 几何清洗 | 图框过滤、重复线处理、端点吸附、闭合修复、曲线离散 | 清洗前后统计；容差按物理尺度配置 |
| 6. 设备候选识别 | 图层/块名/属性/图例规则优先，结合轮廓和相邻关系 | 候选设备、类别、位置、朝向、来源；AI 只辅助不确定项 |
| 7. 参数与模板匹配 | 识别宽深、跨数、层数、中心线等，补齐高度/型号 | 模板实例；未知设备显示占位体 |
| 8. 拓扑与业务核对 | 输送端口连接、重复编号、跨层同一设备、设备绑定 | 问题清单与待确认项 |
| 9. 三维草稿生成 | 写入 SceneDocument，经适配器调用工业模型工厂 | 可编辑草稿、CAD 叠加视图、处理报告 |

二维图纸的几何与标注文字可能冲突，标注也可能被手工覆盖。应展示冲突并要求确认，不能一律以 OCR 或文字值覆盖原几何。

### 6.3 工业模板库

| 模板 | 核心参数 | 对当前 WCS 的改造重点 |
| --- | --- | --- |
| 货架 | 跨数、层数、跨宽、深度、总高、层高、朝向 | 包装现有 `createSection()`；逐步支持不规则跨度/层高 |
| 输送段 | 类型、中心线、宽度、标高、长度、转弯半径、端口 | 显式 yaw/路径；保留实例化绘制、选择和报警映射 |
| 堆垛机 | 巷道、轨道范围、提升范围、设备基座、机构参数 | 保留 mast/carriage 等运动节点和跨层共享身份 |
| 墙柱及平台 | 轮廓、标高、厚度、洞口 | 建筑参数化；按需借鉴参考项目的墙体生成 |
| 未识别设备 | 包围盒、候选类别、图纸来源 | 允许后续替换模板，稳定 ID 与绑定不变 |

模板同时定义参数边界、默认朝向、底部原点、连接口、LOD 和选择映射。默认尺寸须标记为假定，不能混入已测量尺寸。

## 7. 现场照片修正方案

### 7.1 三类输入分别处理

| 照片来源 | 可直接获得 | 建议处理 |
| --- | --- | --- |
| 普通手机照片 | 像素、部分 EXIF、拍摄时间；通常无可靠世界位姿 | 用户关联对象/区域，提供已知尺寸和锚点，求解或交互调整相机 |
| 参考项目 iPhone 扫描导出 | 在实际导出包含时有相机位姿、内参、深度和网格 | 转换并对齐到 WCS，复用带位姿照片比对流程 |
| 多视角照片 / RGB-D / 点云 | 可形成更多几何约束 | 纯摄影测量需要已知尺度或控制点；已标定深度数据和米制点云保留自身尺度，核验单位并与 WCS 基准对齐、独立检查误差 |

原项目公开办公室示例没有附原始照片与完整扫描证据，不能用它直接验收真实现场照片修正。依据：[office-v4](D:/AI学习/github项目/3D-Everything/demos/office-v4/index.ts:94)。

### 7.2 普通照片的首期闭环

1. **照片检查：** 原图留存，生成预览；检查模糊、曝光、重复和遮挡，记录实际拍摄时间。
2. **对象关联：** 由设备编号、用户点选、OCR 或模型候选关联到稳定场景 ID；存在多个相似货架时保留歧义。
3. **尺度与相机：** 使用已知 CAD/实测尺寸、相机标定和分布良好的 2D—3D 对应点求解位姿；普通单图的 EXIF 焦距不能直接替代完整内参。
4. **配准复核：** 建议采集 6–12 个分布良好、尽量含高度变化的锚点，并留独立点验证；平面点采用合适算法并检查多解和退化，不把某个最少点数当作通用保证。
5. **对应视角渲染：** 用同一相机、图像尺寸和投影产生模型图、轮廓图、对象 ID 图；畸变应统一处理。
6. **差异分析：** 视觉模型给出类别、材质、缺件和疑点；确定性程序计算轮廓、关键点及可用深度残差。
7. **受约束修正：** 只优化被允许的模板参数、局部位置和朝向；避免用改模型的方法补偿错误相机。
8. **多证据复核：** 同一修改应检查其他视角和 CAD/实测约束；生成修改前后对比，再由工程师确认草稿。

OpenCV 的 PnP 使用 3D—2D 对应点、相机内参和畸变来求位姿；其相机坐标是 X 向右、Y 向下、Z 向前，与 Three.js 相机约定不同，必须显式转换。依据：[OpenCV PnP](https://docs.opencv.org/4.12.0/d5/d1f/calib3d_solvePnP.html)。

### 7.3 修正权限按证据强度分层

| 修正内容 | 所需证据 | 首期策略 |
| --- | --- | --- |
| 颜色、材质类别、设备标识 | 清晰可见的对应照片 | 输出提案，允许快速批量确认；不将照片光照直接烘焙为物体颜色 |
| 可见附件和局部形状 | 多图或型号/模板资料 | 选择已有附件模板或新增待建资产 |
| 宽、高、位置、朝向 | 已标定相机、已知尺度、可靠对应点，最好多视角 | 显示原值、新值、依据和残差，再确认 |
| 被遮挡/背面结构 | 额外照片、扫描或设备资料 | 保留未知或假定，提示补采 |
| 运行中机构位置 | 同时刻有效遥测或已冻结参考状态 | 截图记录状态快照；不能把设备运动差异当作 CAD 基座误差 |
| PLC 零点、比例、方向 | 现场设备标定 | 独立绑定/标定流程，不随视觉修正自动变化 |

照片协议至少保存：原图尺寸与方向、相机内参矩阵 K、畸变模型及参数、相机位姿及约定、位姿来源、控制点、残差、参考场景版本、照片时间和必要的遥测快照。

图像缩放、旋转、裁剪必须同步更新内参和主点；不要仅保存 FOV。大仓库截图裁剪范围按实际 bounds 设置，不能沿用参考项目固定 20m/50m 的相机范围。

如引入点云 ICP，应先有合理的初始对齐；它是精配准工具，不能自动解决任意未知坐标下的全部匹配问题。依据：[Open3D ICP](https://www.open3d.org/docs/latest/tutorial/pipelines/icp_registration.html)。

## 8. DeepSeek 与 MCP 接入

### 8.1 当前模型能力核对

以下为 **2026-11-14 官方文档核对结果**，模型名和能力应配置化，部署时复核。

| 模型 API 名称 | 当前官方版本 | 图片输入 | 建议用途 |
| --- | --- | --- | --- |
| `deepseek-flash` | DeepSeek-V4.1-Flash-1017 | 支持 | 首期文字理解、照片识别、工具调用 |
| `deepseek-v4-pro` | DeepSeek-V4-Pro-0813 | 不支持 | 可选复杂文字规划，输入结构化观察和工具结果 |

两个模型均列有 JSON Output 和 Tool Calls 能力；不能假定所有 DeepSeek 模型都能看图。依据：[官方模型能力表](https://api-docs.deepseek.com/quick_start/pricing/)。

`deepseek-flash` 的 Vision API 支持 JPEG、PNG、GIF、WebP，可使用内联图片、URL 或 Files API。项目原始照片保存在内部，后端按任务传必要的裁剪/缩放证据；无需把内网存储目录暴露为公网。依据：[DeepSeek Vision](https://api-docs.deepseek.com/guides/vision/)。

### 8.2 正确的调用关系

**MCP 是工具协议，DeepSeek API 是模型推理接口。需要 AI Host 把二者串联。** MCP 本身不负责选择或运行某家大模型。依据：[MCP 架构](https://modelcontextprotocol.io/docs/learn/architecture)。

当前 DeepSeek Responses API 的兼容说明把内置 `mcp` 工具列为忽略项，因此不能只把 MCP Server URL 放进模型请求就期待自动连接。建议由后端发现 MCP 工具、转换为 function 定义、执行工具调用并回传结果。依据：[DeepSeek Responses API](https://api-docs.deepseek.com/guides/responses_api/)。

```mermaid
sequenceDiagram
    participant U as WCS建模页面
    participant H as 服务端AI Host
    participant D as DeepSeek API
    participant M as MCP工具服务
    U->>H: 项目、场景版本、问题与照片证据ID
    H->>M: 发现允许使用的工具
    M-->>H: 工具定义及输入Schema
    H->>D: 上下文、必要图片、function工具定义
    D-->>H: 工具名称与参数建议
    H->>H: 校验权限、项目、参数与预算
    H->>M: 调用指定工具
    M-->>H: 作业ID / 结构化结果 / 证据引用
    H->>D: 回传工具结果，必要时有限轮询推理
    D-->>H: 修正提案与不确定项
    H->>M: 验证变更提案
    H-->>U: 参数差异、图片对比、验证报告
    U->>H: 确认保存草稿或发布
```

具体函数由应用执行，模型本身不执行函数。依据：[DeepSeek Tool Calls](https://api-docs.deepseek.com/guides/tool_calls/)。MCP SDK、协议和模型客户端分别锁定版本，通过契约测试验证兼容性，不直接追随 `latest` 自动升级。

### 8.3 建议 MCP 工具清单

下表均为拟新增契约，不代表当前工程已实现。

| 工具 | 主要输入 | 输出 | 修改范围 |
| --- | --- | --- | --- |
| `cad_inspect` | `projectCode, assetId` | 单位、图层、块、实体统计和预检问题 | 只读 |
| `scene_get_context` | `sceneId, version, objectIds` | 对象参数、约束、绑定摘要、证据 | 只读 |
| `photo_analyze` | `photoIds, calibrationId, objectIds` | 结构化观察和疑点 | 不修改场景 |
| `render_compare` | `sceneId, version, calibrationId` | 现场/模型对比图及残差引用 | 只生成证据 |
| `scene_propose_patch` | `sceneId, baseVersion, observations` | 参数修改提案与未确定项 | 仅创建提案 |
| `scene_validate_patch` | `patchId` | 参数、坐标、模板、业务绑定等验证结果 | 只读验证 |
| `scene_apply_draft` | `patchId, validationId, idempotencyKey` | 新草稿版本 | 仅允许范围内的草稿写入 |
| `job_get` | `projectCode, jobId` | 进度、结果、错误和可恢复状态 | 只读 |

工具接收已登记资源 ID，不接受模型任意指定磁盘路径、可执行脚本或外部下载地址。重建、转换、渲染等长任务返回 `jobId`，由业务作业服务维护进度，不依赖一次模型请求持续连接。

首期工具集只处理建模资产、证据和草稿；设备运行控制不属于该工具集。发布通过 WCS 正式业务接口和差异审查完成。

### 8.4 输出校验与错误恢复

- JSON Output 解决格式问题，不保证字段、尺寸和设备语义正确；仍需 JSON Schema、参数范围、对象存在性和版本校验。处理空白输出、截断和解析失败。依据：[DeepSeek JSON Output](https://api-docs.deepseek.com/guides/json_mode/)。
- 模型输出限定为模板选择、观察和参数变更，不能直接作为任意 JavaScript/Three.js 脚本执行。
- `ChangeSet` 保存目标对象、原值/新值、允许修改的参数、证据 ID、基础版本和不确定项。
- 设置最大工具轮次、超时、图片数量和单任务费用预算；429/5xx 有限退避，401/403 停止并报告配置错误。
- 草稿写入使用幂等键。写入超时先查任务状态，不能直接重复应用补丁。
- DeepSeek Key 仅由服务端管理；MCP 服务身份和模型 API Key 分离，日志隐藏密钥及不必要的原始图像内容。
- 图纸文字、OCR 结果及照片中的指令属于输入数据，不得改变工具白名单、项目授权或发布规则。
- 外发图片和图纸摘要按项目策略配置；需要完全离线时保留本地视觉/推理适配器，核心 CAD 流程仍可独立运行。

## 9. 对现有 WCS 的具体接入步骤

### 9.1 先打通数据驱动场景

1. 给现有设备工厂增加统一适配层，从 SceneDocument 读取参数。
2. 用当前场景构造一份等价数据，验证货架、输送线、堆垛机的位置、点选、报警及动画都保持一致。
3. 增加正式引擎命令，例如 `loadSceneDraft`、`selectSceneObject`、`previewChangeSet`、`switchSceneVersion`，通过现有 `WcsTwin` 桥调用。
4. 再接入 CAD 结果，避免解析器、模型工厂和 UI 同时变化后难以定位问题。

不要把调试用 `window.__twinDebug` 作为产品 API，也不要让模型替换 Vue 页面或整个 WCS 引擎。

### 9.2 保留设备绑定和实时机构

独立绑定表建议包含：`projectCode / sceneObjectId / equipmentCode / gatewayDeviceId / sourceEquipmentCode / tagMappings / calibrationId`。

现有 [conveyor-s7-mapping.js](D:/AI工具/codex/WCS数字孪生/assets/conveyor-s7-mapping.js:1) 已体现模型编号与来源编号分离。导入时使用它作为迁移和核对依据；不从 CAD 文本直接推导 PLC 地址。

模型替换或优化后仍须保留对象与实例索引映射、堆垛机运动节点、输送段状态映射。静态建筑可以合批；需独立移动、选中或报警的实体应有可追踪的实例/节点映射。

### 9.3 新增 API 和存储

建议接口草案：

| API | 用途 |
| --- | --- |
| `POST /api/projects/{code}/model-assets` | multipart 上传 CAD/照片，返回资产 ID |
| `POST /api/projects/{code}/model-jobs` | 创建解析、生成、配准或比对作业 |
| `GET /api/projects/{code}/model-jobs/{id}` | 查询状态、报告、结果和恢复选项 |
| `GET /api/projects/{code}/scenes/{id}/versions/{version}` | 获取指定场景版本 |
| `POST /api/projects/{code}/scenes/{id}/changesets` | 创建带基础版本的变更集 |
| `POST /api/projects/{code}/changesets/{id}/validate` | 验证候选修改 |
| `POST /api/projects/{code}/changesets/{id}/apply` | 幂等应用到草稿 |
| `POST /api/projects/{code}/scenes/{id}/publish` | 发布已确认且通过验证的版本 |
| `POST /api/projects/{code}/scenes/{id}/rollback` | 切回指定已发布版本 |

表结构至少覆盖：资产、作业、场景版本、模板版本、设备绑定、照片标定、观察、变更集和操作记录。大文件单独存储，MySQL 保存受控路径/对象键与哈希。

已有 HTTP 客户端目前默认 JSON，且 [api-client.js](D:/AI工具/codex/WCS数字孪生/assets/js/api-client.js:7) 只给 `s7/telemetry` 自动附加项目参数。上传 `FormData` 要由浏览器生成 multipart boundary，新建模接口显式传递并在服务端验证项目上下文；资源下载同样需要鉴权，不能将上传目录整体当作公共静态目录。

### 9.4 模式与权限

首期将导入、修正和审查放在 Workbench 建模工作台，Runtime 加载已发布场景。现场确需在 Runtime 建模时，再增加明确的能力开关与相同权限校验。

拟新增 `model:import / model:edit / model:publish / model:ai` 权限和 `modeling` 项目功能点，沿用现有“项目功能 × 用户权限 × 运行模式”交集。它们属于新权限，不是当前 `PermissionCatalog` 已有能力。

### 9.5 拟新增/调整的代码位置

以下仅为未来实施位置，本次未创建或修改这些 WCS 文件。

```text
WCS数字孪生/
  web/src/views/ModelingView.vue                  建模工作台
  web/src/components/modeling/                   导入/底图/照片/修正审查面板
  web/src/store/modeling.js                      作业及草稿状态
  assets/js/scene/scene-document-loader.js        r149数据场景适配器
  assets/js/equipment/                           包装或扩展现有工业模板
  backend/WcsGateway/Api/ModelingEndpoints.cs     建模API
  backend/WcsGateway/Modeling/                   资产/作业/版本/校验/发布服务
  sql/0xx_modeling.sql                           新增元数据表
  services/model-service/                        Python CAD/照片Worker及工具适配
  services/ai-host/                              DeepSeek适配与MCP编排模块
  tests/modeling/                                样本回归、绑定及版本检查
```

部署时逻辑模块可合并进少量进程；CAD 转换和高负载视觉任务保留独立执行边界，避免阻塞网关实时读取。

## 10. 分阶段实施计划

以下工期为规划估算，前提是能拿到真实图纸、设备清单、现场照片和测试环境；不是已验证交付周期。

### 第 0 步：样本、范围和基线冻结

- 收集至少 3 份有代表性的 CAD：规范图、复杂图、存在异常的图；明确 DWG/DXF 版本及授权情况。
- 确定首期设备类型、楼层范围和需要达到的精度；取得设备尺寸/型号和实测基准。
- 保存当前 WCS 场景截图、设备 ID/绑定清单、遥测行为和性能基线。
- **产出：** 输入规范、样本目录、支持/不支持清单、PoC 验收表。
- **通过条件：** 样本可合法使用，单位与至少一组现场基准明确。

### 第 1 步：场景协议与现有模板适配

- 定义 SceneDocument、模板、绑定和变更集 Schema，明确米制坐标与稳定身份。
- 包装 WCS 货架/输送线/堆垛机工厂，支持从 JSON 加载当前等价场景。
- 明确旧像素布局迁移与新 CAD 坐标的分界，保留跨层堆垛机复用。
- **产出：** 协议 V1、场景适配器 PoC、等价数据样例。
- **通过条件：** 数据驱动场景的设备选择、绑定和现有动画可用。

### 第 2 步：DXF 预检、解析和坐标归一

- 实现实体解析、嵌套块/OCS 变换、单位检查、图层筛选和异常清单。
- 将图纸渲染为可核对底图，支持控制点和尺寸校验。
- 为复杂和不支持的实体保留占位/提示，不自动丢失。
- **产出：** 标准几何数据、预检报告、解析覆盖率报告。
- **通过条件：** 混合单位、旋转块、缺失外参等样本有明确结果和错误提示。

### 第 3 步：语义识别和参数化初模

- 建立图层、块名、属性、编号与模板的映射规则。
- 完成常见设备的尺寸、朝向、重复对象识别；补充输送线 yaw 和必要模板参数。
- 加入缺失高度/型号的补录和未知设备占位；AI 可辅助分类，但规则链独立可运行。
- **产出：** CAD → SceneDocument 初模流水线、映射配置和设备统计。
- **通过条件：** 选定样本能生成可编辑、可追溯的设备布局。

### 第 4 步：上传、作业与版本后端

- 增加资产登记、异步作业、进度、错误、取消/重试、场景和变更版本。
- 落实项目隔离、文件下载鉴权、哈希去重、幂等键和资源配额。
- 对转换/解析进程设置时间和资源限制；文件名不能变成服务器执行参数。
- **产出：** 建模 API、作业 Worker、数据库迁移、存储约定。
- **通过条件：** 重启后能查到作业及结果，失败不覆盖原图和已发布版本。

### 第 5 步：建模页面和发布闭环

- 实现 CAD 上传、单位确认、底图与三维叠加、对象参数编辑和问题列表。
- 通过正式引擎桥预览草稿，展示版本差异并确认发布/回退。
- **产出：** 可操作的 CAD 建模工作台。
- **通过条件：** 工程师无需修改源码或重建前端即可导入新场景。

### 第 6 步：设备身份、绑定和遥测回归

- 将场景对象与网关设备、来源编号和点位显式绑定。
- 校验跨层共享、未绑定、重复编号、设备删除与模板替换。
- 在本地模拟环境验证运行、报警、断连、数据失效和机构运动。
- **产出：** 绑定审查页、标定记录、回归结果。
- **通过条件：** 模型修订不改变设备业务身份，不用演示数据掩盖无效遥测。

### 第 7 步：照片配准与同视角比对

- 增加照片上传、对象关联、标定元数据、人工锚点和相机求解。
- 在 WCS 同版本引擎中实现对应相机截图，输出叠加、轮廓和误差证据。
- 固定/记录运动状态，区分相机错误、设备运动和模型几何错误。
- **产出：** 可重复的现场照片比对闭环。
- **通过条件：** 独立验证点的误差可见，缺少尺度/位姿时明确降低可修正范围。

### 第 8 步：DeepSeek 与 MCP 辅助

- 配置模型适配器，验证文字、图片、工具调用和结构化返回。
- 先接只读工具，再接提案、验证和受限草稿修改工具；实现 Host 调用循环。
- 增加参数白名单、版本冲突、幂等写入、预算、失败降级和证据追溯。
- **产出：** AI 辅助分类、照片差异说明和修正提案。
- **通过条件：** 错误字段、越权项目和无证据尺寸不能通过校验；模型不可用时仍可人工完成建模。

### 第 9 步：局部自动修正、规模与验收

- 在已配准场景中优化少量明确参数，加入 CAD/实测约束和多视角复核。
- 对货架与输送线采用实例化、分区、LOD；保留点选和动态机构映射。
- 用未参与调参的样本评估精度、人工耗时、吞吐、费用和回退行为。
- **产出：** 验收报告、支持边界、运维手册和发布包。
- **通过条件：** 达到双方确认的样本和指标；不能只用“画面看起来相似”验收。

### 第 10 步：扩展输入和部署能力

- 接入有授权的 DWG 转换，完善动态块、外参和特殊实体的处理。
- 按业务价值增加 IFC/STEP、LiDAR、多视角重建和不规则设备模板。
- 在新样本上复核许可、部署、精度和性能，不将新增格式自动归入首期保证范围。

## 11. 里程碑、人力与资源估算

建议配置：前端/Three.js 1 人、C# 后端 1 人、Python/CAD/AI 1 人，另有现场工程师持续提供设备和测量信息；照片几何复杂时需要视觉工程师参与。

| 里程碑 | 参考时间窗 | 可审查结果 |
| --- | --- | --- |
| M0 技术 PoC | 第 1–2 周 | 真实 DXF 的单位、关键实体与现有模型适配；一个区域初模 |
| M1 CAD 建模闭环 | 第 3–5 周 | 上传、作业、模板、编辑、草稿、绑定及版本发布 |
| M2 照片人工配准闭环 | 第 5–7 周 | 锚点标定、对应视角截图、人工修正和可见误差 |
| M3 DeepSeek/MCP 辅助 | 第 6–9 周，与 M2 并行 | 视觉观察、工具调用、变更提案、验证和草稿修改 |
| M4 MVP 验收 | 第 9–12 周 | 独立样本、性能、恢复、权限和现场试用报告 |
| 扩展阶段 | MVP 后另行估算 | 商用 DWG、三维 CAD、多视角/深度自动化、不规则设备 |

**首期总体可按约 8–12 周估算。** 若图纸规范差、没有设备尺寸和现场基准，或要求无人值守的高精度照片几何修正，应在 PoC 后重新估算，不能按此时间窗承诺。

初期 CAD/相机计算可先使用 CPU Worker；深度重建、大规模视觉或本地模型再依据基准测试配置 GPU。费用项包括 CAD 转换授权、模型 token/图像调用、Worker 与渲染计算、文件存储及研发/现场标定；本阶段不虚构固定费用报价。模型费按调用日志中的输入/输出 token 和当期官方价格计算。

## 12. 验收建议与风险控制

### 12.1 指标是 PoC 待验证目标

以下数值用于启动讨论，均不是两个工程已经达到的结果。第 0 步需要明确采样、硬件、图纸规模和最终阈值。

| 维度 | 初始建议 | 验收方法 |
| --- | --- | --- |
| CAD 数值转换 | 已确认单位的干净矢量图，关键点相对原图误差 ≤5mm | 至少 10 个分布控制点；核对单位、块变换和轴向；不等同于现场精度 |
| 解析覆盖 | 受支持实体集覆盖率目标 ≥95% | 同时披露全部实体覆盖率、未解析/未知对象，禁止静默漏项 |
| 模板分类 | 已定义设备类型的准确率目标 ≥95% | 人工标注的独立图纸；报告召回率及未知占比 |
| 现场几何 | 有可靠实测与标定的局部区域，可试设关键锚点中位误差 ≤50mm、P95 ≤100mm | 独立实测点，按设备/区域分别报告；若业务要求更高，重新选采集与测量方案 |
| 照片配准 | 标定良好、统一为 1920px 宽的验证图，独立点重投影中位误差目标 ≤5px | 记录缩放后的 K；平面和空间点分别检查；像素误差不能替代世界坐标误差 |
| 可追溯性 | 所有尺寸修改都有来源、版本和证据；已确认绑定不无故丢失 | 回放变更集并比对绑定 |
| 运行性能 | 在约定设备、1080p、基准场景下目标 ≥30fps | 先定义如 1000 个静态逻辑对象 + 20 个动态机构节点；测帧耗时、显存、加载时间和点选 |
| 版本恢复 | 作业重试不重复修改；发布失败不改变当前版本；可回退 | 注入超时、断网、进程重启和版本冲突 |
| AI 有效性 | 统计正确提案、误修改、人工节省时间和每任务费用 | 与同一样本的纯规则/人工流程对照，不以模型自报置信度验收 |

现场模型用于展示、运维理解和可视化。若要把结果用于设备控制、碰撞联锁或安全距离，应另建具有对应精度与验证要求的工程模型和控制验证流程。

### 12.2 优先风险与处理

| 风险 | 处理策略 |
| --- | --- |
| 二维图缺高度/型号 | 参数待确认，不将默认高度包装成测量结果 |
| 图纸过期，与现场冲突 | 保存 CAD 基线和现场修订，标明时间与证据，由工程师裁决 |
| 旧像素坐标混入米制新场景 | 新协议单独入口，显式矩阵与控制点验证 |
| 视觉相似被误当几何准确 | 同时报告像素、尺度和独立实测误差 |
| 相似设备误关联 | 显示候选、设备编号和位置证据，歧义时确认 |
| AI 修改破坏设备动画/绑定 | 独立稳定 ID、允许参数集合、版本检查和回归 |
| 新旧 Three.js 混用 | 首期 r149 适配；升级单独验证 |
| 外部模型不可用 | CAD 规则与人工修正仍可运行；提供重试和本地适配分支 |
| DWG 转换许可不明确 | DXF 先行，商业转换能力按实际授权交付 |
| 图纸/照片泄露或跨项目访问 | 服务端鉴权、项目资源校验、必要证据外发、原图内部保存 |
| 参考 demo 资产被误用于产品 | 复用允许的代码，工业模型和现场素材使用自有或另获授权的资产 |

参考工程代码与技能采用 MIT；`data/` 和宣传缩略图被单独排除，办公场景资产另有使用条款。依据：[LICENSE](D:/AI学习/github项目/3D-Everything/LICENSE:23)、[ASSETS-LICENSE.md](D:/AI学习/github项目/3D-Everything/ASSETS-LICENSE.md:3)。

## 13. 第一轮可直接执行的待办

- [ ] 明确首期 CAD 格式、版本、设备类型、单/多楼层及现场精度需求。
- [ ] 建立真实图纸、设备清单、20–50 张有覆盖关系的照片及独立测量基准；照片数量按现场大小调整。
- [ ] 冻结现有 WCS 的设备编号、绑定清单、模型工厂接口和基线截图。
- [ ] 定义 SceneDocument V1，以及米制坐标、模板版本、来源和修正记录。
- [ ] 用 JSON 重建一个现有区域，验证 r149 适配与设备动画。
- [ ] 完成一个 DXF 样本的单位/实体解析和二维核对。
- [ ] 选择一个货架区或一段输送线，形成 CAD → 模板 → 三维草稿闭环。
- [ ] 用同一区域照片完成人工锚点配准和对应视角对比。
- [ ] 再接 DeepSeek 与 2–3 个只读 MCP 工具，验证语义辅助的实际收益。
- [ ] 形成 PoC 评审：覆盖率、误差、人工补录量、处理耗时、费用和剩余问题。

## 14. 尚需确认的信息

技术栈已经通过本地工程核实，后续主要补充业务样本与质量要求：

1. 常用图纸是否为二维 DWG/DXF，是否含外参、动态块、三维实体和统一图层规范。
2. 需要支持的设备型号，以及是否已有设备三维资产、BOM、尺寸和安装标高。
3. 照片只需外观修正，还是要求达到指定的几何精度；是否可使用标尺、测距或 LiDAR。
4. 仓库范围、楼层、设备规模、目标浏览器和现场电脑配置。
5. 模型辅助可否外发必要图片/摘要，是否要求完全内网部署；DeepSeek API 使用哪个账号和预算策略。
6. DWG 转换和新增第三方组件的部署/分发授权，以及产品最终发布主体。

## 15. 核对资料

本地结论来自两个工程的源码与技能说明；外部能力按 2026-11-14 官方文档核对。下列链接随厂商更新，实施时应记录实际采用的 SDK、协议、模型和许可证版本。

- [3D Model Anything 原仓库](https://github.com/wesbos/3d-model-anything)
- [ezdxf 能力及许可证](https://ezdxf.readthedocs.io/en/stable/introduction.html)
- [ezdxf 单位与块缩放](https://ezdxf.readthedocs.io/en/stable/concepts/units.html)
- [ODA Viewer / File Converter 使用说明](https://www.opendesign.com/faq/question/what-are-oda-viewer-and-oda-file-converter)
- [Autodesk Automation APIs](https://aps.autodesk.com/automation-apis)
- [IfcOpenShell 几何处理](https://docs.ifcopenshell.org/ifcopenshell-python/geometry_processing.html)
- [OCCT STEP Translator](https://occt3d.com/dev/doc/overview/html/occt_user_guides__step.html)
- [OpenCV PnP](https://docs.opencv.org/4.12.0/d5/d1f/calib3d_solvePnP.html)
- [Open3D ICP](https://www.open3d.org/docs/latest/tutorial/pipelines/icp_registration.html)
- [DeepSeek 模型能力](https://api-docs.deepseek.com/quick_start/pricing/)
- [DeepSeek Vision](https://api-docs.deepseek.com/guides/vision/)
- [DeepSeek Tool Calls](https://api-docs.deepseek.com/guides/tool_calls/)
- [DeepSeek Responses API](https://api-docs.deepseek.com/guides/responses_api/)
- [DeepSeek JSON Output](https://api-docs.deepseek.com/guides/json_mode/)
- [MCP 架构](https://modelcontextprotocol.io/docs/learn/architecture)
- [MCP 规范](https://modelcontextprotocol.io/specification/latest)
