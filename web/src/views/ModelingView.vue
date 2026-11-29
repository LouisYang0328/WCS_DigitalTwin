<template>
  <div class="modeling-page">
    <main>
      <div class="title-row">
        <div>
          <h1>建模工作台</h1>
          <p class="subtitle">
            导入图纸、核对现场照片、修正草稿并发布场景。
          </p>
        </div>
        <div class="badge-row">
          <span class="badge" :class="project.capabilities?.mode === 'Workbench' ? 'ok' : 'warn'">
            {{ project.capabilities?.mode || 'Runtime' }}
          </span>
          <span v-if="!can('model:edit')" class="badge warn">只读（缺 model:edit）</span>
        </div>
      </div>

      <form class="scene-picker" @submit.prevent="switchScene">
        <label class="field inline"><span>当前场景</span>
          <select v-model="requestedScene" :disabled="sceneBusy" @change="onScenePick">
            <option v-for="id in sceneIds" :key="id" :value="id">{{ id }}</option>
            <option value="__new__">＋ 新建场景…</option>
          </select>
        </label>
        <label v-if="creatingScene" class="field inline"><span>新场景名</span>
          <input v-model.trim="newSceneName" maxlength="64" pattern="[a-z0-9][a-z0-9._\-]{0,63}"
            placeholder="例如 asrs-2f" :disabled="sceneBusy">
        </label>
        <button class="ghost" :disabled="sceneBusy || !canSwitchScene">切换场景</button>
        <span class="hint">本项目 {{ sceneIds.length }} 个场景</span>
        <span v-if="!creatingScene && sceneId !== requestedScene" class="hint">正在查看 {{ sceneId }}</span>
      </form>

      <div class="tabs">
        <button v-for="tab in tabs" :key="tab.key" type="button" :class="{ on: activeTab === tab.key }"
          @click="openTab(tab.key)">{{ tab.label }}</button>
      </div>

      <p v-if="error" class="alert error">{{ error }}</p>
      <p v-if="notice" class="alert ok">{{ notice }}</p>

      <!-- ================= 导入 ================= -->
      <section v-show="activeTab === 'import'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>1. 选择图纸</h2>
            <span class="hint">支持 ASCII DXF（R2000–R2018）；二进制 DXF 会被预检拒绝。</span>
          </div>
          <div class="card-body">
            <div class="upload-row">
              <input id="dxfFile" ref="fileInput" type="file" accept=".dxf" @change="onFileChange">
              <label class="field inline">
                <span>楼层</span>
                <select v-model.number="floorLevel">
                  <option v-for="floor in floors" :key="floor.level" :value="floor.level">
                    {{ floor.name }}（{{ floor.level }}F, 标高 {{ floor.elevation || 0 }}m）
                  </option>
                  <option v-if="!floors.length" :value="1">一层（1F）</option>
                </select>
              </label>
              <button class="primary" type="button" :disabled="busy || !file" @click="startImport">
                {{ busy ? '处理中…' : '上传并解析' }}
              </button>
            </div>
            <p class="hint">楼层标高来自项目管理 → 建模配置；改层请先去项目管理页维护。</p>
          </div>
        </div>

        <div v-if="job" class="card">
          <div class="card-head">
            <h2>2. 解析进度</h2>
            <span class="badge" :class="statusTone(job.status)">{{ job.status }}</span>
          </div>
          <div class="card-body">
            <div class="progress"><i :style="{ width: (job.progress || 0) + '%' }"></i></div>
            <p class="hint">阶段：{{ job.stage || '-' }} · 尝试 {{ job.attempt || 0 }} 次<span
              v-if="job.cancelRequested"> · 已请求取消</span></p>
            <div class="actions">
              <button type="button" class="ghost" :disabled="busy" @click="refreshJob">刷新</button>
              <button v-if="job.status === 'queued' || job.status === 'running'" type="button" class="ghost"
                @click="cancelJob">取消作业</button>
              <button type="button" class="primary" :disabled="busy || job.status !== 'succeeded'"
                @click="importDraft">导入为草稿</button>
            </div>
            <p v-if="job.status === 'waiting_input'" class="alert warn">
              质量清单存在阻断项，作业停在待补录。请在下方问题列表修正图纸后重新上传。
            </p>
            <pre v-if="job.error" class="report">{{ prettyJson(job.error) }}</pre>
          </div>
        </div>

        <div v-if="report" class="card">
          <div class="card-head">
            <h2>3. 预检与质量</h2>
            <div class="badge-row">
              <span class="badge" :class="statusTone(report.precheck?.status)">预检 {{ report.precheck?.status }}</span>
              <span class="badge" :class="statusTone(report.quality?.status)">质量 {{ report.quality?.status }}</span>
            </div>
          </div>
          <div class="card-body">
            <div class="metric-row">
              <div class="metric"><b>{{ report.entities?.entities ?? '-' }}</b><span>实体</span></div>
              <div class="metric"><b>{{ report.coverage?.nestedInserts ?? 0 }}</b><span>嵌套块</span></div>
              <div class="metric"><b>{{ report.cleanup?.removed?.duplicates ?? 0 }}</b><span>重复几何</span></div>
              <div class="metric"><b>{{ report.cleanup?.removed?.frames ?? 0 }}</b><span>图框</span></div>
              <div class="metric"><b>{{ report.quality?.summary?.objects ?? 0 }}</b><span>设备对象</span></div>
            </div>

            <h3>待确认 / 阻断项</h3>
            <p v-if="!qualityItems.length" class="hint">没有待确认项。</p>
            <ul v-else class="issue-list">
              <li v-for="(item, index) in qualityItems" :key="index" :class="item.severity">
                <span class="code">{{ item.code }}</span>
                <span class="msg">{{ item.message }}</span>
                <small v-if="item.objectId">{{ item.objectId }}</small>
              </li>
            </ul>

            <h3>预检问题</h3>
            <p v-if="!precheckItems.length" class="hint">预检无问题。</p>
            <ul v-else class="issue-list">
              <li v-for="(item, index) in precheckItems" :key="index" :class="item.severity">
                <span class="code">{{ item.code }}</span>
                <span class="msg">{{ item.message }}</span>
                <small v-if="item.suggestion">{{ item.suggestion }}</small>
              </li>
            </ul>

            <details class="raw">
              <summary>原始报告（覆盖率 / 清洗 / 分类）</summary>
              <pre class="report">{{ prettyJson({ coverage: report.coverage, cleanup: report.cleanup, classification: report.classification, entities: report.entities }) }}</pre>
            </details>
          </div>
        </div>
      </section>

      <!-- ================= 版本与对象 ================= -->
      <section v-show="activeTab === 'versions'" class="layout two-col">
        <div class="card">
          <div class="card-head">
            <h2>版本</h2>
            <button type="button" class="ghost" @click="loadVersions">刷新</button>
          </div>
          <div class="card-body">
            <template v-if="!versions.length">
              <p class="hint">尚无场景版本；请先在「导入」页生成草稿，或直接从项目模板载入初始基线。</p>
              <button v-if="hasTemplateScene && canEditWorkbench" type="button" class="ghost"
                :disabled="busy" @click="importTemplateScene">从模板载入初始草稿</button>
            </template>
            <ul v-else class="version-list">
              <li v-for="version in versions" :key="version.version" :class="{ on: version.version === selectedVersion }"
                @click="selectVersion(version)">
                <div class="version-line">
                  <b>{{ version.version }}</b>
                  <span class="badge" :class="statusTone(version.status === 'published' ? 'succeeded' : 'draft')">
                    {{ version.status }}
                  </span>
                </div>
                <small>{{ version.objectCount }} 对象 · {{ formatTime(version.createdAt) }} · {{ version.createdBy }}</small>
              </li>
            </ul>
          </div>
        </div>

        <div class="card">
          <div class="card-head">
            <h2>对象（{{ objects.length }}）</h2>
            <span v-if="selectedVersion" class="hint">基线 {{ selectedVersion }}</span>
          </div>
          <div class="card-body">
            <p v-if="!objects.length" class="hint">选择左侧版本查看对象。</p>
            <div v-else class="table-wrap">
              <table>
                <thead>
                  <tr><th>对象</th><th>类型</th><th>规则</th><th>尺寸 (m)</th><th>朝向</th><th>修改</th></tr>
                </thead>
                <tbody>
                  <tr v-for="item in objects" :key="item.id">
                    <td class="mono">{{ item.id }}</td>
                    <td>{{ item.kind }}</td>
                    <td>{{ item.params?.rule || '-' }}</td>
                    <td class="mono">{{ item.size?.width }} × {{ item.size?.length }} × {{ item.size?.height }}</td>
                    <td class="mono">{{ item.yawDeg }}°</td>
                    <td>
                      <button v-if="can('model:edit')" type="button" class="link" @click="openEdit(item)">编辑</button>
                      <span v-else class="hint">-</span>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
            <div class="actions">
              <button type="button" class="ghost" :disabled="!selectedVersion" @click="openPreview">三维预览</button>
              <label class="check"><input type="checkbox" v-model="allowUnbound"> 允许未绑定静态对象</label>
              <button type="button" class="primary" :disabled="busy || !selectedVersion || !can('model:publish')"
                @click="publish(selectedVersion)">发布选中版本</button>
            </div>
            <p v-if="summary" class="hint">
              绑定：{{ summary.bound }}/{{ summary.objects }} 已绑定 · 冲突 {{ summary.conflicts }} · 跨层未绑定 {{ summary.crossFloorUnbound?.length || 0 }}
            </p>
          </div>
        </div>

        <div v-if="editing" class="card modal">
          <div class="card-head">
            <h2>编辑对象</h2>
            <button type="button" class="ghost" @click="editing = null">关闭</button>
          </div>
          <div class="card-body">
            <p class="mono">{{ editing.id }}</p>
            <div class="form-grid">
              <label class="field"><span>朝向 yawDeg</span>
                <input v-model.number="editForm.yawDeg" type="number" step="0.1"></label>
              <label class="field"><span>高度 height (m)</span>
                <input v-model.number="editForm.height" type="number" step="0.05" min="0.05"></label>
            </div>
            <p class="hint">
              假定值：{{ (editing.assumed || []).join('、') || '无' }}；
              来源：图纸编号 {{ editing.source?.drawingNo }} / 句柄 {{ editing.source?.handle || '-' }}
            </p>
            <div class="actions">
              <button type="button" class="ghost" @click="editing = null">取消</button>
              <button type="button" class="primary" :disabled="busy || !can('model:edit')" @click="submitChange">提交变更</button>
            </div>
            <p class="hint">变更集只能修改参数与几何，不能改对象 ID/类型/楼层；提交后生成新草稿版本。</p>
          </div>
        </div>
      </section>

      <!-- ================= 绑定 ================= -->
      <section v-show="activeTab === 'bindings'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>绑定审查</h2>
            <button type="button" class="ghost" @click="loadBindings">刷新</button>
          </div>
          <div class="card-body">
            <div v-if="summary" class="metric-row">
              <div class="metric"><b>{{ summary.objects }}</b><span>场景对象</span></div>
              <div class="metric"><b>{{ summary.bound }}</b><span>已绑定</span></div>
              <div class="metric"><b>{{ summary.unbound }}</b><span>未绑定</span></div>
              <div class="metric"><b>{{ summary.conflicts }}</b><span>冲突</span></div>
              <div class="metric"><b>{{ summary.crossFloorUnbound?.length || 0 }}</b><span>跨层未绑定</span></div>
            </div>
            <p v-if="summary && !summary.readyToPublish" class="alert warn">
              发布被阻断：存在冲突或跨层设备未绑定（跨层设备必须各自对应一个网关设备）。
            </p>

            <div class="table-wrap">
              <table>
                <thead>
                  <tr><th>对象</th><th>业务编号</th><th>网关 ID</th><th>协议</th><th>状态</th><th></th></tr>
                </thead>
                <tbody>
                  <tr v-for="row in bindingRows" :key="row.id">
                    <td class="mono">{{ row.id }}<small v-if="row.crossFloor"> · 跨层</small></td>
                    <td><input v-model.trim="row.businessCode" maxlength="40" :disabled="!can('model:edit')"></td>
                    <td><input v-model.trim="row.gatewayId" maxlength="64" :disabled="!can('model:edit')"></td>
                    <td>
                      <select v-model="row.protocol" :disabled="!can('model:edit')">
                        <option value="none">none</option><option value="s7">s7</option><option value="modbus">modbus</option>
                      </select>
                    </td>
                    <td>
                      <select v-model="row.status" :disabled="!can('model:edit')">
                        <option value="draft">draft</option><option value="confirmed">confirmed</option>
                        <option value="conflict">conflict</option><option value="unbound">unbound</option>
                      </select>
                    </td>
                    <td class="actions-cell">
                      <button type="button" class="link" :disabled="busy || !can('model:edit')" @click="saveBinding(row)">保存</button>
                      <button v-if="row.bound" type="button" class="link danger" :disabled="busy || !can('model:edit')"
                        @click="deleteBinding(row)">解绑</button>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
            <p class="hint">业务编号在同一场景内唯一；跨层设备（floor=*）只允许一个运行实例，必须绑定到唯一网关设备。</p>
          </div>
        </div>
      </section>

      <PhotoWorkbench v-if="photoVisible && (activeTab === 'photo' || photoOpened)"
        v-show="activeTab === 'photo'" :key="base + '/' + sceneId"
        :base="base" :scene-id="sceneId" :versions="versions" :preferred-version="selectedVersion"
        :config="photoConfig" :config-path="photoConfigPath" :can-edit="canEditWorkbench"
        :active="activeTab === 'photo'" @corrected="photoCorrected" />

      <!-- ================= AI 辅助建模 ================= -->
      <section v-show="activeTab === 'ai'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>AI 辅助建模</h2>
            <span class="badge" :class="aiCapabilities.enabled ? 'ok' : 'warn'">
              {{ aiCapabilities.enabled ? `${aiCapabilities.provider} · ${aiCapabilities.model}` : '离线启发式' }}
            </span>
          </div>
          <div class="card-body">
            <p class="hint">
              AI 只产出草稿：场景/照片变更集须人工批准才生成版本；前端 JS 补丁须人工审批、复核基线哈希后才写入项目级覆盖
              （项目 assets 目录），不改前端源码、不自动构建。密钥按项目只存服务端，配置一次后仅显示 <code>sk-****尾号</code>。
            </p>

            <!-- ===== 项目级 AI 服务配置（Key 只回脱敏值） ===== -->
            <div class="ai-section">
              <div class="ai-section-head">
                <h3>AI 服务配置</h3>
                <span class="badge" :class="aiConfig.live ? 'ok' : 'warn'">
                  {{ aiConfig.live ? `${aiConfig.provider} · ${aiConfig.model}` : '离线启发式' }}
                </span>
                <span class="hint">{{ aiConfig.hasApiKey ? `已配置密钥 ${aiConfig.apiKeyMasked}` : '尚未配置密钥' }}</span>
              </div>
              <p v-if="!canEditAiConfig" class="hint">仅项目管理员（manage:projects）可在 Workbench 模式修改配置。</p>
              <div class="form-grid">
                <label class="field"><span>服务商</span>
                  <select v-model="aiVendorId" :disabled="!canEditAiConfig" @change="applyVendor">
                    <option v-for="vendor in aiVendors" :key="vendor.id" :value="vendor.id">{{ vendor.label }}</option>
                  </select>
                </label>
                <label class="field"><span>服务商网址（Chat Completions）</span>
                  <input v-model.trim="aiConfigForm.endpoint" :disabled="!canEditAiConfig"
                    :title="aiConfigForm.endpoint"
                    placeholder="https://api.deepseek.com/chat/completions">
                </label>
                <label class="field"><span>模型</span>
                  <PickOrInput v-model.trim="aiConfigForm.model" :options="modelOptions"
                    :disabled="!canEditAiConfig" placeholder="手动输入模型名，以厂商控制台为准" />
                </label>
                <label class="field"><span>视觉模型（可选）</span>
                  <PickOrInput v-model.trim="aiConfigForm.visionModel" :options="visionOptions"
                    :disabled="!canEditAiConfig" placeholder="手动输入视觉模型名" />
                </label>
                <label class="field"><span>API Key</span>
                  <input v-model="aiConfigForm.apiKey" type="password" autocomplete="new-password"
                    :disabled="!canEditAiConfig"
                    :placeholder="aiConfig.hasApiKey ? `已保存 ${aiConfig.apiKeyMasked}，留空 = 不修改` : 'sk-...'">
                </label>
                <label class="field"><span>超时（秒）</span>
                  <input v-model.number="aiConfigForm.timeoutSeconds" type="number" min="5" max="180"
                    :disabled="!canEditAiConfig">
                </label>
              </div>
              <!-- 对话日志目录：默认在项目目录下的 log，可改为网关本机任意可写文件夹 -->
              <div class="upload-row log-dir-row">
                <label class="field inline grow"><span>对话日志目录（运行网关的那台电脑）</span>
                  <input v-model.trim="aiConfigForm.logDirectory" :disabled="!canEditAiConfig"
                    :placeholder="`留空 = 默认 ${aiConfig.logDirectoryEffective || '项目目录下的 log'}`">
                </label>
                <button class="ghost" type="button" :disabled="aiConfigBusy || !canEditAiConfig"
                  @click="openLogDirPicker">选择文件夹</button>
                <button class="ghost" type="button" :disabled="aiConfigBusy || !canEditAiConfig || !aiConfigForm.logDirectory"
                  @click="probeLogDir">检查可写</button>
                <button class="link" type="button"
                  :disabled="!canEditAiConfig || !aiConfigForm.logDirectory" @click="aiConfigForm.logDirectory = ''">恢复默认</button>
              </div>
              <p v-if="logDirProbe" class="hint" :class="logDirProbe.ok ? 'ok-text' : 'warn-text'">{{ logDirProbe.text }}</p>
              <p class="hint">项目问答的每条对话都以 txt 文本记录到该目录，文件名 <code>ask-日期.txt</code>，每天自动切换到新文件（旧文件不再改动）；修改后点击「保存配置」生效。</p>
              <p v-if="currentVendor?.note" class="hint vendor-note">{{ currentVendor.note }}</p>
              <div class="check-row">
                <label class="check"><input v-model="aiConfigForm.enabled" type="checkbox"
                  :disabled="!canEditAiConfig" @change="enabledTouchedByUser = true"> 启用模型服务</label>
                <label class="check"><input v-model="aiConfigForm.supportsVision" type="checkbox"
                  :disabled="!canEditAiConfig"> 支持图片输入</label>
                <label class="check"><input v-model="aiConfigForm.supportsJsonMode" type="checkbox"
                  :disabled="!canEditAiConfig"> 支持 JSON 模式</label>
              </div>
              <div class="actions">
                <button class="primary" type="button" :disabled="aiConfigBusy || !canEditAiConfig"
                  @click="saveAiConfig">保存配置</button>
                <button class="ghost" type="button" :disabled="aiConfigBusy || !canTestAi"
                  @click="testAiConfig">测试连接</button>
                <button class="link danger" type="button"
                  :disabled="aiConfigBusy || !canEditAiConfig || !aiConfig.hasApiKey" @click="clearAiKey">清除密钥</button>
              </div>
              <p v-if="aiConfigTest" class="ai-test-feedback"
                :class="aiConfigTest.pending ? 'pending' : (aiConfigTest.ok ? 'ok' : 'warn')" role="status">
                {{ aiConfigTest.text }}
              </p>
            </div>

            <!-- ===== 项目问答 ===== -->
            <div class="ai-section">
              <div class="ai-section-head">
                <h3>项目问答</h3>
                <span class="badge">{{ aiCapabilities.enabled ? '模型回答' : '离线统计' }}</span>
              </div>
              <p class="hint">基于当前项目的场景对象、绑定、版本与照片统计作答；未配置模型时只回答数量类问题，不会编造数据。</p>
              <div class="upload-row">
                <label class="field inline grow"><span>询问项目</span>
                  <input v-model.trim="aiQuestion" maxlength="500" placeholder="例如：本项目有多少台堆垛机设备？"
                    @keyup.enter="askProject">
                </label>
                <button class="primary" type="button" :disabled="aiAsking || !aiQuestion" @click="askProject">
                  {{ aiAsking ? '查询中…' : '提问' }}
                </button>
              </div>
              <div class="quick-questions">
                <button v-for="item in quickQuestions" :key="item" class="ghost" type="button"
                  :disabled="aiAsking" @click="askQuick(item)">{{ item }}</button>
              </div>
              <p v-if="aiAskError" class="alert warn">{{ aiAskError }}</p>
            </div>

            <!-- ===== 对话日志：只展示最新一条，内容来自服务端 txt 日志 ===== -->
            <div class="ai-section">
              <div class="ai-section-head">
                <h3>对话日志</h3>
                <span class="hint">只展示最新一条</span>
              </div>
              <p class="hint mono log-path">
                {{ aiLogLatest?.file ? `${aiLogLatest.directory}${aiLogLatest.file}` : `${aiLogLatest?.directory || ''}（今天还没有记录）` }}
              </p>
              <div v-if="aiLogLatest?.entry" class="answer-item">
                <div class="answer-line">
                  <b>{{ aiLogLatest.entry.question }}</b>
                  <span class="badge" :class="logBadgeClass(aiLogLatest.entry)">{{ logBadgeText(aiLogLatest.entry) }}</span>
                </div>
                <p class="answer-text">{{ aiLogLatest.entry.answer }}</p>
                <small class="hint">
                  {{ aiLogLatest.entry.time }} · 场景 {{ aiLogLatest.entry.sceneId || 'default' }} ·
                  {{ aiLogLatest.entry.actor || 'system' }} · 耗时 {{ aiLogLatest.entry.latencyMs }} ms<br>
                  依据：{{ aiLogLatest.entry.summary || '无' }}
                </small>
              </div>
              <p v-else class="hint">今天还没有对话记录，提问后会自动写入 txt 日志（每天一个文件）。</p>
            </div>

            <div class="upload-row">
              <label class="field inline"><span>基线版本</span>
                <select v-model="aiBaseVersion">
                  <option v-for="version in versions" :key="version.version" :value="version.version">{{ version.version }}</option>
                </select>
              </label>
              <label class="field inline"><span>补充说明（可选）</span>
                <input v-model.trim="aiHint" maxlength="200" placeholder="例如：只检查朝向">
              </label>
              <button class="ghost" type="button" :disabled="aiBusy || !aiBaseVersion" @click="generateProposal">
                生成文本提案
              </button>
              <button v-if="!versions.length && hasTemplateScene && canEditWorkbench" class="ghost" type="button"
                :disabled="busy || aiBusy" @click="importTemplateScene">从模板载入基线版本</button>
            </div>

            <h3>照片理解（Vision）</h3>
            <div class="upload-row">
              <label class="field inline"><span>现场照片</span>
                <select v-model="aiPhotoId">
                  <option value="">请选择照片资产</option>
                  <option v-for="asset in photoAssets" :key="asset.id" :value="asset.id">{{ asset.displayName }}</option>
                </select>
              </label>
              <label class="field inline"><span>标定记录（可选）</span>
                <select v-model="aiCalibrationId">
                  <option value="">不使用</option>
                  <option v-for="item in calibrations" :key="item.id" :value="item.id">
                    {{ item.id.slice(0, 8) }} · {{ item.status }}
                  </option>
                </select>
              </label>
              <button class="ghost" type="button"
                :disabled="aiBusy || !aiCapabilities.supportsVision || !aiBaseVersion || !aiPhotoId"
                @click="generateVisionProposal">生成照片提案</button>
            </div>
            <div class="upload-row photo-upload">
              <label class="field inline"><span>上传现场照片</span>
                <input ref="aiPhotoInput" type="file" accept="image/png,image/jpeg,image/gif,image/webp"
                  @change="onAiPhotoChange">
              </label>
              <button class="ghost" type="button"
                :disabled="aiPhotoBusy || !aiPhotoFile || !canEditWorkbench" @click="uploadAiPhoto">
                {{ aiPhotoBusy ? '上传中…' : '上传并选用' }}
              </button>
              <span class="hint">JPEG / PNG / GIF / WebP，≤
                {{ aiConfig.maxImageBytes ? Math.round(aiConfig.maxImageBytes / 1048576) : 8 }} MB</span>
            </div>
            <p v-if="!photoAssets.length" class="hint">
              还没有照片资产：请在上方直接上传，或到「照片配准与修正」页签上传后再回来选择。
            </p>
            <p v-if="!aiCapabilities.supportsVision" class="hint">
              照片提案当前不可用：请在「AI 服务配置」里填入密钥、启用服务并勾选「支持图片输入」。
            </p>

            <h3>前端 JS 补丁</h3>
            <div class="upload-row">
              <label class="field inline"><span>目标脚本</span>
                <select v-model="aiPatchFile">
                  <option value="layout.js">layout.js（场景布局）</option>
                  <option value="mapping.js">mapping.js（S7 映射）</option>
                </select>
              </label>
              <button class="ghost" type="button"
                :disabled="aiBusy || !aiCapabilities.supportsJsPatch || !aiBaseVersion"
                @click="generatePatchProposal">生成补丁提案</button>
            </div>
            <p class="hint">
              补丁是精确片段替换（find / replace）；审批时会复核基线哈希、片段唯一命中与危险代码，
              通过后写入项目级覆盖并刷新页面加载新脚本。
            </p>

            <p v-if="aiError" class="alert warn">{{ aiError }}</p>
            <h3>待审批 / 历史</h3>
            <p v-if="!proposals.length" class="hint">还没有提案。</p>
            <ul v-else class="version-list">
              <li v-for="proposal in proposals" :key="proposal.id">
                <div class="version-line">
                  <b>{{ proposal.id.slice(0, 8) }}</b>
                  <span class="badge" :class="statusTone(proposal.status === 'approved' ? 'succeeded' : proposal.status === 'rejected' ? 'fail' : 'draft')">
                    {{ proposal.status }}
                  </span>
                  <span class="badge">{{ proposalLabel(proposal.proposalType) }}</span>
                </div>
                <small>{{ proposal.provider }}@{{ proposal.model }} · 基线 {{ proposal.baseVersion }} ·
                  {{ proposalCount(proposal) }}</small>
                <p class="hint">{{ proposal.rationale }}</p>

                <div v-if="proposal.proposalType === 'js-patch' && proposal.patch" class="patch-diff">
                  <div class="patch-file">
                    目标 {{ proposal.patch.targetFile }} · 基线 {{ (proposal.patch.baseSha256 || '').slice(0, 12) }}
                  </div>
                  <div v-for="(item, index) in proposal.patch.replacements || []" :key="index" class="patch-row">
                    <div class="patch-reason"><b>理由</b> {{ item.reason || '-' }}</div>
                    <pre class="patch-old">- {{ item.find }}</pre>
                    <pre class="patch-new">+ {{ item.replace }}</pre>
                  </div>
                </div>

                <div class="actions" v-if="proposal.status === 'pending'">
                  <button v-if="proposal.proposalType === 'js-patch'" type="button" class="primary"
                    :disabled="aiBusy || !can('manage:projects')" @click="decideProposal(proposal, true)">
                    审批并应用补丁
                  </button>
                  <button v-else type="button" class="primary" :disabled="aiBusy" @click="decideProposal(proposal, true)">
                    批准并生成版本
                  </button>
                  <button type="button" class="ghost" :disabled="aiBusy" @click="decideProposal(proposal, false)">拒绝</button>
                </div>
                <p v-else-if="proposal.proposalType === 'js-patch' && proposal.resultVersion" class="hint">
                  已应用：{{ proposal.resultVersion }}
                </p>
                <p v-else-if="proposal.resultVersion" class="hint">结果版本：{{ proposal.resultVersion }}</p>
              </li>
            </ul>
          </div>
        </div>

        <!-- ===== 文件夹选择弹层（对话日志目录）：只列文件夹名 ===== -->
        <div v-if="logDirPicker.open" class="dir-picker-overlay" @keyup.esc="closeLogDirPicker">
          <div class="dir-picker" role="dialog" aria-modal="true" aria-label="选择对话日志文件夹">
            <div class="dir-picker-head">
              <b>选择对话日志文件夹</b>
              <button class="link" type="button" @click="closeLogDirPicker">关闭</button>
            </div>
            <p class="hint">列出的是运行网关那台电脑上的文件夹；目录不存在时可以直接粘贴路径。</p>
            <div class="upload-row">
              <label class="field inline grow"><span>当前路径</span>
                <input v-model="logDirPicker.typed" @keyup.enter="browseLogDirTyped"
                  :placeholder="logDirPicker.path || '例如 D:\\WCS\\logs'">
              </label>
              <button class="ghost" type="button" :disabled="logDirPicker.busy" @click="browseLogDirTyped">转到</button>
              <button class="ghost" type="button" :disabled="logDirPicker.busy || (!logDirPicker.parent && logDirPicker.path)"
                @click="goLogDirParent">上一级</button>
            </div>
            <p v-if="logDirPicker.error" class="alert warn">{{ logDirPicker.error }}</p>
            <ul class="dir-list">
              <li v-if="logDirPicker.busy"><span class="hint">正在读取…</span></li>
              <li v-else-if="!logDirPicker.entries.length && !logDirPicker.error"><span class="hint">该目录下没有子文件夹</span></li>
              <li v-for="name in logDirPicker.entries" :key="name">
                <button type="button" class="dir-entry" @click="enterLogDir(name)">📁 {{ name }}</button>
              </li>
            </ul>
            <div class="actions">
              <button class="primary" type="button" :disabled="logDirPicker.busy || !logDirPicker.path"
                @click="pickLogDir">选择此文件夹</button>
              <button class="ghost" type="button" @click="closeLogDirPicker">取消</button>
            </div>
          </div>
        </div>
      </section>
    </main>
  </div>
</template>

<script setup>
import { computed, onMounted, onBeforeUnmount, ref, watch } from 'vue';
import { useRouter } from 'vue-router';
import { apiRequest } from '../api';
import { can } from '../store/auth';
import { project, projectPath } from '../store/project';
import { formatTime, prettyJson, statusTone } from '../utils/format';
import PhotoWorkbench from '../components/modeling/PhotoWorkbench.vue';
import PickOrInput from '../components/modeling/PickOrInput.vue';

const TERMINAL_JOB_STATUSES = ['succeeded', 'failed', 'waiting_input', 'cancelled'];

const router = useRouter();
const activeTab = ref('import');
const sceneId = ref('default');
const requestedScene = ref('default');
const sceneIds = ref(['default']);
// 场景下拉：列出本项目已有场景，选中即切换；「＋新建场景…」保留原有的手工命名能力。
const newSceneName = ref('');
const NEW_SCENE_PATTERN = /^[a-z0-9][a-z0-9._-]{0,63}$/;
const creatingScene = computed(() => requestedScene.value === '__new__');
const canSwitchScene = computed(() => creatingScene.value
  ? NEW_SCENE_PATTERN.test(newSceneName.value.trim())
  : Boolean(requestedScene.value) && requestedScene.value !== sceneId.value);
const switchingScene = ref(false);
const photoOpened = ref(false);
const floorLevel = ref(1);
const file = ref(null);
const fileInput = ref(null);
const busy = ref(false);
const error = ref('');
const notice = ref('');
const job = ref(null);
const report = ref(null);
const versions = ref([]);
const selectedVersion = ref('');
const sceneDocument = ref(null);
const summary = ref(null);
const bindings = ref([]);
const editing = ref(null);
const editForm = ref({ yawDeg: 0, height: 1 });
const allowUnbound = ref(false);

// 轮询状态与 AI 提案状态前置声明：sceneBusy 等 computed 会引用它们，
// 避免依赖 <script setup> 中后置 const 的求值时机，后续维护更安全。
const aiBaseVersion = ref('');
const aiHint = ref('');
const aiBusy = ref(false);
const aiError = ref('');
const aiProvider = ref('');
const proposals = ref([]);
const photoAssets = ref([]);
const calibrations = ref([]);
const aiPhotoId = ref('');
const aiCalibrationId = ref('');
const aiPatchFile = ref('layout.js');

// 项目级 AI 配置 / 问答 / 照片上传。配置与场景无关，切场景不重置，但问答历史随场景清空。
const projectBase = computed(() => `/api/projects/${encodeURIComponent(project.code)}`);
const canEditAiConfig = computed(() =>
  project.capabilities?.mode === 'Workbench' && can('manage:projects'));
const aiConfig = ref({
  configured: false, enabled: false, provider: 'deepseek',
  endpoint: 'https://api.deepseek.com/chat/completions', model: 'deepseek-flash',
  visionModel: '', supportsVision: true, supportsJsonMode: true, timeoutSeconds: 45,
  maxImageBytes: 8388608, hasApiKey: false, apiKeyMasked: '', live: false,
  logDirectory: '', logDirectoryEffective: ''
});
const aiConfigForm = ref({
  endpoint: '', model: '', visionModel: '', provider: '', apiKey: '',
  enabled: false, supportsVision: true, supportsJsonMode: true, timeoutSeconds: 45,
  // 空串 = 默认目录（项目目录下的 log）。
  logDirectory: ''
});
const aiConfigBusy = ref(false);
const aiConfigTest = ref(null);
let enabledTouchedByUser = false;
// 首次填入 Key 时自动勾选启用开关，避免"填了 Key 保存后却仍是离线启发式"的困惑。
watch(() => aiConfigForm.value.apiKey, value => {
  if (!aiConfig.value.hasApiKey && !enabledTouchedByUser && !aiConfigForm.value.enabled && value.trim()) {
    aiConfigForm.value.enabled = true;
  }
});
const aiConfigDirty = computed(() => {
  const form = aiConfigForm.value;
  const saved = aiConfig.value;
  return Boolean(form.apiKey.trim())
    || form.enabled !== Boolean(saved.enabled)
    || form.provider !== (saved.provider || '')
    || form.endpoint !== (saved.endpoint || '')
    || form.model !== (saved.model || '')
    || form.visionModel !== (saved.visionModel || '')
    || form.supportsVision !== Boolean(saved.supportsVision)
    || form.supportsJsonMode !== Boolean(saved.supportsJsonMode)
    || (Number(form.timeoutSeconds) || 45) !== (saved.timeoutSeconds || 45)
    || form.logDirectory !== (saved.logDirectory || '');
});
// 服务商目录由后端下发（国内主流 OpenAI 兼容厂商），接口不可用时用内置兜底。
const aiVendors = ref([
  {
    id: 'deepseek', label: 'DeepSeek（深度求索）',
    endpoint: 'https://api.deepseek.com/chat/completions', model: 'deepseek-flash',
    visionModel: '', supportsVision: true, supportsJsonMode: true,
    models: ['deepseek-flash'], visionModels: ['deepseek-flash'], note: ''
  },
  {
    id: 'custom', label: '自定义（其他 OpenAI 兼容服务）',
    endpoint: '', model: '', visionModel: '', supportsVision: true, supportsJsonMode: true,
    models: [], visionModels: [], note: ''
  }
]);
const aiVendorId = ref('deepseek');
const currentVendor = computed(() => aiVendors.value.find(item => item.id === aiVendorId.value) || null);
const modelOptions = computed(() =>
  (currentVendor.value?.models || []).map(name => ({ value: name, label: name })));
const visionOptions = computed(() => [
  { value: '', label: '留空（复用主模型）' },
  ...(currentVendor.value?.visionModels || []).map(name => ({ value: name, label: name }))
]);
// 已保存或刚输入了 Key 即可试连；试连直接用当前表单，不要求先保存。
const canTestAi = computed(() => Boolean(aiConfigForm.value.apiKey.trim()) || Boolean(aiConfig.value.hasApiKey));
const aiQuestion = ref('');
const aiAsking = ref(false);
const aiAskError = ref('');
// 对话日志只保留最新一条，内容来自服务端 txt 日志（跨页面刷新、跨场景都在）。
const aiLogLatest = ref(null);
// 文件夹选择弹层：只列文件夹名，由服务端在网关所在机器上读取。
const logDirPicker = ref({ open: false, path: '', parent: '', entries: [], busy: false, error: '', typed: '' });
const logDirProbe = ref(null);
const quickQuestions = ['多少台堆垛机设备？', '多少段输送设备？', '楼层对象分布？', '有多少照片资产？'];
const aiPhotoInput = ref(null);
const aiPhotoFile = ref(null);
const aiPhotoBusy = ref(false);

let pollTimer = null;
let pollInFlight = false;
// 代次令牌：切换场景或卸载后递增，在途轮询响应一律丢弃，防止旧场景数据写回新场景。
let generation = 0;

const base = computed(() => `/api/projects/${encodeURIComponent(project.code)}/modeling`);
const photoConfig = computed(() => project.capabilities?.photoConfig);
const photoVisible = computed(() => Boolean(photoConfig.value?.enabled));
// AI 能力由服务端下发（不含密钥）：离线时禁用照片与补丁入口，避免发出注定失败的请求。
const aiCapabilities = computed(() => project.capabilities?.ai || {
  enabled: false, provider: 'heuristic', model: 'rules-v1',
  supportsVision: false, supportsJsPatch: false
});
const canEditWorkbench = computed(() => project.capabilities?.mode === 'Workbench' && can('model:edit'));
const hasTemplateScene = computed(() => Boolean(project.capabilities?.scene?.hasTemplateScene));
const photoConfigPath = computed(() => can('manage:projects') ? {
  path: projectPath(project.code, '/admin'), query: { tab: 'model' }, hash: '#photo-config'
} : '');
const tabs = computed(() => [
  { key: 'import', label: '导入' },
  { key: 'versions', label: '版本与对象' },
  { key: 'bindings', label: '绑定' },
  ...(photoVisible.value ? [{ key: 'photo', label: '照片配准与修正' }] : []),
  { key: 'ai', label: 'AI 辅助' }
]);
const sceneBusy = computed(() => busy.value || aiBusy.value || switchingScene.value ||
  ['queued', 'running'].includes(job.value?.status));
const floors = computed(() => project.capabilities?.model?.floors || []);
const objects = computed(() => sceneDocument.value?.objects || []);
const qualityItems = computed(() => report.value?.quality?.items || []);
const precheckItems = computed(() => report.value?.precheck?.issues || []);

// 绑定表格是可编辑的：computed 每次重算都会生成全新行对象，
// v-model 写在其上会被下一次依赖变化直接冲掉。改用 ref 持有行副本，
// 只在「对象集合 / 绑定列表」真正变化时重建。
const bindingRows = ref([]);
function syncBindingRows() {
  const byObject = new Map(bindings.value.map(item => [item.objectId, item]));
  bindingRows.value = objects.value.map(item => {
    const current = byObject.get(item.id) || {};
    return {
      id: item.id,
      crossFloor: item.floor === '*',
      bound: byObject.has(item.id),
      businessCode: current.businessCode || item.source?.drawingNo || '',
      drawingNo: item.source?.drawingNo || '',
      gatewayId: current.gatewayId || '',
      protocol: current.protocol || 'none',
      status: current.status || 'draft'
    };
  });
}

function clearMessages() { error.value = ''; notice.value = ''; }

function openTab(key) {
  if (key === 'photo') photoOpened.value = true;
  activeTab.value = key;
}

async function photoCorrected(version) {
  await loadVersions();
  const item = versions.value.find(item => item.version === version);
  if (item) await selectVersion(item);
}

function onFileChange(event) {
  const selected = event.target.files && event.target.files[0];
  file.value = selected || null;
}

async function upload() {
  const form = new FormData();
  form.append('kind', 'dxf');
  form.append('file', file.value);
  return apiRequest(`${base.value}/assets`, { method: 'POST', body: form });
}

async function startImport() {
  clearMessages();
  if (!file.value) { error.value = '请选择 DXF 文件。'; return; }
  if (!can('model:edit')) { error.value = '当前账号没有 model:edit 权限。'; return; }
  const token = generation;
  busy.value = true;
  job.value = null;
  report.value = null;
  try {
    const asset = await upload();
    const payload = {
      assetId: asset.id,
      kind: 'dxf.parse',
      input: {
        sceneId: sceneId.value || 'default',
        floors: floorLevel.value === 1 && !floors.value.length
          ? [{ level: 1, name: '一层', elevation: 0 }]
          : floors.value.filter(floor => floor.level === floorLevel.value)
      }
    };
    const created = await apiRequest(`${base.value}/jobs`, { method: 'POST', body: JSON.stringify(payload) });
    if (token !== generation) return;
    job.value = created;
    startPolling();
  } catch (exception) {
    if (token !== generation) return;
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

function startPolling() {
  stopPolling();
  pollTimer = setInterval(refreshJob, 900);
}
function stopPolling() {
  if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
}
// 切场景 / 卸载时同时作废旧请求；仅清定时器不足以阻止在途响应写回状态。
function invalidatePendingRequests() {
  generation += 1;
  stopPolling();
  // 新场景可以立即开始自己的轮询；旧请求的 finally 带旧 token，不会误释放这里的占用。
  pollInFlight = false;
}
onBeforeUnmount(invalidatePendingRequests);

async function refreshJob() {
  const tracked = job.value;
  if (!tracked || pollInFlight) return;
  const token = generation;
  const jobId = tracked.id;
  pollInFlight = true;
  try {
    const current = await apiRequest(`${base.value}/jobs/${encodeURIComponent(jobId)}`);
    if (token !== generation || job.value?.id !== jobId) return;
    job.value = current;
    if (TERMINAL_JOB_STATUSES.includes(current.status)) {
      stopPolling();
      await loadJobReport(current, token);
    }
  } catch (exception) {
    if (token !== generation) return;
    stopPolling();
    error.value = exception.message;
  } finally {
    if (token === generation) pollInFlight = false;
  }
}

// 作业产出里带着预检/覆盖/清洗/质量四份报告，导入页要原样展示，不能只显示"成功"。
async function loadJobReport(current, token = generation) {
  if (!current.hasOutput) return;
  try {
    const document = await apiRequest(`${base.value}/jobs/${encodeURIComponent(current.id)}/scene`);
    if (token !== generation) return;
    report.value = {
      precheck: document.precheck || null,
      coverage: document.coverage || null,
      cleanup: document.cleanup || null,
      quality: document.quality || null,
      classification: document.classification || null,
      entities: { entities: document.objects?.length ?? 0 }
    };
  } catch (exception) {
    if (token !== generation) return;
    error.value = `读取作业报告失败：${exception.message}`;
  }
}

async function cancelJob() {
  if (!job.value) return;
  const token = generation;
  const jobId = job.value.id;
  try {
    const updated = await apiRequest(`${base.value}/jobs/${encodeURIComponent(jobId)}/cancel`, { method: 'POST' });
    if (token === generation && job.value?.id === jobId) job.value = updated;
  } catch (exception) {
    if (token !== generation) return;
    error.value = exception.message;
  }
}

async function importDraft() {
  clearMessages();
  if (!job.value) { error.value = '请先完成一次解析作业。'; return; }
  busy.value = true;
  try {
    const result = await apiRequest(`${base.value}/import`, {
      method: 'POST',
      body: JSON.stringify({ jobId: job.value.id, sceneId: sceneId.value || 'default' })
    });
    notice.value = `已导入草稿 ${result.info.version}（${result.info.objectCount} 个对象）。`;
    if (!sceneIds.value.includes(sceneId.value)) sceneIds.value.push(sceneId.value);
    await loadVersions();
    selectedVersion.value = result.info.version;
    await selectVersion(result.info);
    activeTab.value = 'versions';
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function importTemplateScene() {
  clearMessages();
  busy.value = true;
  try {
    const target = sceneId.value || 'default';
    const result = await apiRequest(
      `${base.value}/scenes/import-template?sceneId=${encodeURIComponent(target)}`,
      { method: 'POST' }
    );
    notice.value = `已从模板载入初始草稿 ${result.info.version}（${result.info.objectCount} 个对象）。`;
    if (!sceneIds.value.includes(target)) sceneIds.value.push(target);
    await loadVersions();
    await selectVersion(result.info);
    aiBaseVersion.value = result.info.version;
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function loadVersions() {
  const token = generation;
  try {
    const list = await apiRequest(`${base.value}/scenes?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    if (token !== generation) return;
    versions.value = list;
  } catch (exception) {
    if (token !== generation) return;
    versions.value = [];
    if (exception.status !== 404) error.value = exception.message;
  }
}

async function selectVersion(version) {
  selectedVersion.value = version.version;
  const token = generation;
  try {
    const detail = await apiRequest(
      `${base.value}/scenes/${encodeURIComponent(version.version)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    if (token !== generation) return;
    sceneDocument.value = detail.sceneDocument;
    await loadBindings();
  } catch (exception) {
    if (token !== generation) return;
    sceneDocument.value = null;
    error.value = exception.message;
  }
}

function openEdit(item) {
  editing.value = item;
  editForm.value = { yawDeg: item.yawDeg ?? 0, height: item.size?.height ?? 1 };
}

async function submitChange() {
  clearMessages();
  if (!editing.value || !selectedVersion.value) return;
  busy.value = true;
  try {
    const body = {
      schemaVersion: 1,
      projectCode: project.code,
      changeSetId: `ui-${Date.now()}`,
      baseVersion: selectedVersion.value,
      idempotencyKey: `ui-${project.code}-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      author: 'ui',
      origin: 'manual',
      changes: [
        { objectId: editing.value.id, field: 'yawDeg', after: Number(editForm.value.yawDeg), unit: 'deg' },
        { objectId: editing.value.id, field: 'size.height', after: Number(editForm.value.height), unit: 'm' }
      ]
    };
    const result = await apiRequest(
      `${base.value}/scenes/${encodeURIComponent(selectedVersion.value)}/changes?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      { method: 'POST', body: JSON.stringify(body) });
    notice.value = `变更已应用，生成 ${result.info.version}（${result.applied} 条）。`;
    editing.value = null;
    await loadVersions();
    await selectVersion(result.info);
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

function openPreview() {
  if (!selectedVersion.value) return;
  router.push({
    path: projectPath(project.code), query: { scene: sceneId.value }, hash: `#preview=${selectedVersion.value}`
  });
}

async function publish(version) {
  clearMessages();
  busy.value = true;
  try {
    const query = new URLSearchParams({
      sceneId: sceneId.value || 'default',
      allowUnbound: String(allowUnbound.value)
    });
    // 用当前已发布版本作为并发基线：期间若有人发布了别的版本，后端 expectPublished 校验返回 409。
    const published = versions.value.find(item => item.status === 'published');
    if (published) query.set('expectPublished', published.version);
    await apiRequest(`${base.value}/scenes/${encodeURIComponent(version)}/publish?${query}`, { method: 'POST' });
    notice.value = `已发布 ${version}；Runtime 现在读取该版本。`;
    await loadVersions();
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

function bindingSummaryUrl() {
  const query = new URLSearchParams({ sceneId: sceneId.value || 'default' });
  if (selectedVersion.value) query.set('version', selectedVersion.value);
  return `${base.value}/bindings/summary?${query}`;
}

async function refreshBindingSummary() {
  const result = await apiRequest(bindingSummaryUrl());
  summary.value = result?.summary ?? null;
}

async function loadBindings() {
  const token = generation;
  try {
    const list = await apiRequest(
      `${base.value}/bindings?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    if (token !== generation) return;
    bindings.value = list;
    // 先建行再取摘要：没有场景版本时 summary 会 404，但不能因此让表格停留在旧场景的对象上。
    syncBindingRows();
  } catch (exception) {
    if (token !== generation) return;
    if (exception.status !== 404) error.value = exception.message;
    return;
  }
  try {
    await refreshBindingSummary();
  } catch (exception) {
    if (token !== generation) return;
    if (exception.status !== 404) error.value = exception.message;
  }
}

async function saveBinding(row) {
  clearMessages();
  busy.value = true;
  try {
    const result = await apiRequest(
      `${base.value}/bindings/${encodeURIComponent(row.id)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      {
        method: 'PUT',
        body: JSON.stringify({
          businessCode: row.businessCode, gatewayId: row.gatewayId, protocol: row.protocol,
          status: row.status, sourceDrawingNo: row.drawingNo
        })
      });
    if (result.summary) summary.value = result.summary;
    else await refreshBindingSummary();
    // 只更新刚保存的行，不重建整张表：其他行可能还有尚未保存的输入。
    row.bound = true;
    const saved = result.binding;
    if (saved) {
      row.businessCode = saved.businessCode ?? row.businessCode;
      row.gatewayId = saved.gatewayId ?? row.gatewayId;
      row.protocol = saved.protocol ?? row.protocol;
      row.status = saved.status ?? row.status;
    }
    notice.value = `已保存 ${row.id} 的绑定。`;
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function deleteBinding(row) {
  clearMessages();
  busy.value = true;
  try {
    await apiRequest(
      `${base.value}/bindings/${encodeURIComponent(row.id)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      { method: 'DELETE' });
    row.bound = false;
    row.gatewayId = '';
    row.status = 'draft';
    await refreshBindingSummary();
    notice.value = `已解绑 ${row.id}。`;
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}


// ---------------- 项目级 AI 配置 / 问答 / 照片 ----------------
function syncAiConfigForm(config) {
  enabledTouchedByUser = false;
  aiConfig.value = { ...config };
  aiConfigForm.value = {
    endpoint: config.endpoint || '',
    model: config.model || '',
    visionModel: config.visionModel || '',
    provider: config.provider || '',
    // Key 永不带回输入框：留空即"不修改"，脱敏值只作为 placeholder 展示。
    apiKey: '',
    enabled: Boolean(config.enabled),
    supportsVision: Boolean(config.supportsVision),
    supportsJsonMode: Boolean(config.supportsJsonMode),
    timeoutSeconds: config.timeoutSeconds || 45,
    logDirectory: config.logDirectory || ''
  };
  if (config?.capabilities && project.capabilities) project.capabilities.ai = config.capabilities;
  aiVendorId.value = detectVendor(config);
}

function safeOrigin(value) {
  try { return value ? new URL(value).origin : ''; } catch { return ''; }
}

// 已保存配置 → 服务商：显式 custom 保持 custom；否则先按标识匹配，再按网址域名匹配。
function detectVendor(config) {
  if (config.provider === 'custom') return 'custom';
  const direct = aiVendors.value.find(item => item.id === config.provider && item.id !== 'custom');
  if (direct) return direct.id;
  const origin = safeOrigin(config.endpoint);
  if (origin) {
    const match = aiVendors.value.find(item => item.endpoint && safeOrigin(item.endpoint) === origin);
    if (match) return match.id;
  }
  return 'custom';
}

async function loadAiVendors() {
  try {
    const list = await apiRequest('/api/ai/vendors');
    if (Array.isArray(list) && list.length) aiVendors.value = list;
  } catch {
    // 目录接口不可用时保留内置兜底（DeepSeek + 自定义），不阻塞配置。
  }
  aiVendorId.value = detectVendor(aiConfig.value);
}

function applyVendor() {
  const vendor = currentVendor.value;
  if (!vendor) return;
  aiConfigTest.value = null;
  // 自定义只切换标识，保留已填的网址与模型，避免一键清空用户输入。
  if (vendor.id === 'custom') {
    aiConfigForm.value.provider = 'custom';
    return;
  }
  Object.assign(aiConfigForm.value, {
    provider: vendor.id,
    endpoint: vendor.endpoint,
    model: vendor.model,
    visionModel: vendor.visionModel,
    supportsVision: vendor.supportsVision,
    supportsJsonMode: vendor.supportsJsonMode
  });
}

async function loadAiConfig() {
  try {
    syncAiConfigForm(await apiRequest(`${projectBase.value}/ai/config`));
  } catch {
    // 配置接口不可用时保持离线默认值，不阻塞建模工作台其他功能。
  }
}

// 保存与试连共用同一份表单载荷，保证"测通的就是将保存的"。
function aiConfigPayload() {
  const form = aiConfigForm.value;
  return {
    enabled: form.enabled,
    provider: form.provider,
    endpoint: form.endpoint,
    model: form.model,
    visionModel: form.visionModel,
    supportsVision: form.supportsVision,
    supportsJsonMode: form.supportsJsonMode,
    timeoutSeconds: Number(form.timeoutSeconds) || 45,
    apiKey: form.apiKey.trim(),
    logDirectory: form.logDirectory.trim()
  };
}

async function saveAiConfig() {
  aiConfigBusy.value = true;
  aiConfigTest.value = { pending: true, ok: false, text: '正在保存配置…' };
  aiError.value = '';
  try {
    const result = await apiRequest(`${projectBase.value}/ai/config`, {
      method: 'PUT',
      body: JSON.stringify(aiConfigPayload())
    });
    syncAiConfigForm(result);
    // 局部刷新 capabilities.ai：按钮立即可用，无需整页重载（scene.key 未变）。
    if (project.capabilities) project.capabilities.ai = result.capabilities;
    const message = result.live
      ? 'AI 服务配置已保存，模型能力已启用。'
      : 'AI 服务配置已保存（当前仍为离线启发式，请填写 API Key 并勾选「启用模型服务」）。';
    notice.value = message;
    aiConfigTest.value = { pending: false, ok: Boolean(result.live), text: message };
    logDirProbe.value = null;
    // 对话日志目录可能已变：按新目录重新读取最新一条。
    await loadAiLogLatest();
  } catch (exception) {
    aiError.value = exception.message;
    aiConfigTest.value = { pending: false, ok: false, text: `保存失败：${exception.message}` };
  } finally { aiConfigBusy.value = false; }
}

async function clearAiKey() {
  if (!window.confirm('确定清除已保存的 API Key？清除后模型服务将回退到离线启发式。')) return;
  aiConfigBusy.value = true;
  aiError.value = '';
  try {
    const result = await apiRequest(`${projectBase.value}/ai/config`, {
      method: 'PUT', body: JSON.stringify({ clearApiKey: true, enabled: false })
    });
    syncAiConfigForm(result);
    if (project.capabilities) project.capabilities.ai = result.capabilities;
    aiConfigTest.value = { pending: false, ok: true, text: 'API Key 已清除，已恢复离线启发式。' };
    notice.value = 'API Key 已清除。';
  } catch (exception) {
    aiError.value = exception.message;
    aiConfigTest.value = { pending: false, ok: false, text: `清除失败：${exception.message}` };
  } finally { aiConfigBusy.value = false; }
}

async function testAiConfig() {
  aiConfigBusy.value = true;
  aiConfigTest.value = { pending: true, ok: false, text: '正在连接服务商…' };
  try {
    // 带上当前表单（含尚未保存的 Key）：服务端只叠加试连，不落盘。
    const result = await apiRequest(`${projectBase.value}/ai/config/test`, {
      method: 'POST',
      body: JSON.stringify(aiConfigPayload())
    });
    let suffix = '';
    if (result.ok) {
      if (!aiConfigForm.value.enabled) {
        suffix = '（尚未勾选「启用模型服务」，勾选并点击「保存配置」后才会生效）';
      } else if (!aiConfig.value.live || aiConfigDirty.value) {
        suffix = '（测试通过但尚未保存，请点击「保存配置」使模型服务生效）';
      }
    }
    aiConfigTest.value = {
      pending: false,
      ok: Boolean(result.ok),
      text: result.ok
        ? `连接成功 · ${result.model} · ${result.latencyMs} ms${result.reply ? ` · ${result.reply}` : ''}${suffix}`
        : `连接失败：${result.detail || '未知原因'}`
    };
  } catch (exception) {
    aiConfigTest.value = { pending: false, ok: false, text: `连接失败：${exception.message}` };
  } finally { aiConfigBusy.value = false; }
}

function logBadgeClass(entry) {
  if (entry.source === 'model') return 'ok';
  return entry.source === 'error' ? 'bad' : 'warn';
}

function logBadgeText(entry) {
  if (entry.source === 'model') return `模型 · ${entry.model}`;
  return entry.source === 'error' ? '失败' : '离线统计';
}

// 对话日志最新一条：服务端读今天的 ask-日期.txt 尾部，页面只展示这一条。
async function loadAiLogLatest() {
  const token = generation;
  try {
    const latest = await apiRequest(`${projectBase.value}/ai/log/latest`);
    if (token !== generation) return;
    aiLogLatest.value = { directory: latest.directory, file: latest.file, entry: latest.entry || null };
  } catch {
    // 日志接口不可用时保持空白，不阻塞提问。
  }
}

async function askProject(questionText) {
  // 事件对象（click / keyup）不是字符串，此时取输入框的值。
  const question = (typeof questionText === 'string' ? questionText : aiQuestion.value).trim();
  if (!question || aiAsking.value) return;
  aiAsking.value = true;
  aiAskError.value = '';
  try {
    await apiRequest(`${projectBase.value}/ai/ask`, {
      method: 'POST',
      body: JSON.stringify({ question, sceneId: sceneId.value || 'default' })
    });
    if (typeof questionText !== 'string') aiQuestion.value = '';
  } catch (exception) { aiAskError.value = exception.message; }
  finally {
    // 成功与失败都已写入 txt 日志：统一从日志读回最新一条展示。
    await loadAiLogLatest();
    aiAsking.value = false;
  }
}

function askQuick(item) {
  aiQuestion.value = item;
  return askProject(item);
}

// ---------- 对话日志目录：输入 / 选择文件夹 / 检查可写 ----------
function openLogDirPicker() {
  if (!canEditAiConfig.value) return;
  const picker = logDirPicker.value;
  picker.typed = '';
  picker.error = '';
  picker.open = true;
  // 从当前填写的目录（或默认目录）开始浏览；目录不存在时服务端会上溯到最近的上级。
  browseLogDir(aiConfigForm.value.logDirectory || aiConfig.value.logDirectoryEffective || '');
}

async function browseLogDir(path) {
  const picker = logDirPicker.value;
  picker.busy = true;
  picker.error = '';
  try {
    const listing = await apiRequest(`${projectBase.value}/ai/config/log/dirs${path ? `?path=${encodeURIComponent(path)}` : ''}`);
    if (!picker.open) return;
    if (listing.error) {
      picker.error = listing.error;
      return;
    }
    picker.path = listing.path || '';
    picker.parent = listing.parent || '';
    picker.entries = listing.directories || [];
  } catch (exception) {
    picker.error = exception.message;
  } finally { picker.busy = false; }
}

// 弹层里手输路径回车 / 点击「转到」。
function browseLogDirTyped() {
  const typed = logDirPicker.value.typed.trim();
  browseLogDir(typed);
}

function goLogDirParent() {
  const parent = logDirPicker.value.parent;
  if (parent) browseLogDir(parent);
}

// 盘符层（path 为空）：只能点具体盘符；其余层可双击进入、也可直接选中当前层。
function enterLogDir(name) {
  const picker = logDirPicker.value;
  const target = picker.path ? joinLogDirPath(picker.path, name) : name;
  browseLogDir(target);
}

function joinLogDirPath(parent, name) {
  const separator = parent.includes('/') && !parent.includes('\\') ? '/' : '\\';
  return /[\\/]$/.test(parent) ? `${parent}${name}` : `${parent}${separator}${name}`;
}

function pickLogDir() {
  const picker = logDirPicker.value;
  if (!picker.path) return;
  aiConfigForm.value.logDirectory = picker.path;
  logDirProbe.value = null;
  picker.open = false;
}

function closeLogDirPicker() {
  logDirPicker.value.open = false;
}

async function probeLogDir() {
  logDirProbe.value = { pending: true, ok: false, text: '正在检查目录…' };
  try {
    const result = await apiRequest(`${projectBase.value}/ai/config/log/probe`, {
      method: 'POST', body: JSON.stringify({ path: aiConfigForm.value.logDirectory.trim() })
    });
    logDirProbe.value = { pending: false, ok: Boolean(result.ok), text: result.detail };
  } catch (exception) {
    logDirProbe.value = { pending: false, ok: false, text: `检查失败：${exception.message}` };
  }
}

function onAiPhotoChange(event) {
  aiPhotoFile.value = event.target.files?.[0] || null;
}

async function uploadAiPhoto() {
  if (!aiPhotoFile.value) return;
  aiPhotoBusy.value = true;
  aiError.value = '';
  try {
    const form = new FormData();
    form.append('kind', 'photo');
    form.append('file', aiPhotoFile.value);
    const asset = await apiRequest(`${base.value}/assets`, { method: 'POST', body: form });
    await loadAiContext();
    aiPhotoId.value = asset.id;
    aiPhotoFile.value = null;
    if (aiPhotoInput.value) aiPhotoInput.value.value = '';
    notice.value = `照片「${asset.displayName}」已上传并选用。`;
  } catch (exception) {
    aiError.value = /已关闭照片功能/.test(exception.message)
      ? `${exception.message} 请在「项目管理 → 建模配置」中开启照片功能后重试。`
      : exception.message;
  } finally { aiPhotoBusy.value = false; }
}

// ---------------- AI 辅助建模 ----------------
function proposalLabel(type) {
  if (type === 'js-patch') return 'JS 补丁';
  if (type === 'photo') return '照片提案';
  return '文本提案';
}
function proposalCount(proposal) {
  return proposal.proposalType === 'js-patch'
    ? `${(proposal.patch?.replacements || []).length} 条替换`
    : `${(proposal.changes || []).length} 条变更`;
}

async function generateProposal() {
  aiBusy.value = true; aiError.value = '';
  try {
    const result = await apiRequest(`${base.value}/ai/proposals`, {
      method: 'POST',
      body: JSON.stringify({ sceneId: sceneId.value || 'default', baseVersion: aiBaseVersion.value, hint: aiHint.value })
    });
    aiProvider.value = result.proposal.provider;
    notice.value = `已生成文本提案（${result.applied} 条变更），等待审批。`;
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function generateVisionProposal() {
  aiBusy.value = true; aiError.value = '';
  try {
    const result = await apiRequest(`${base.value}/ai/vision-proposals`, {
      method: 'POST',
      body: JSON.stringify({
        sceneId: sceneId.value || 'default', baseVersion: aiBaseVersion.value,
        photoAssetId: aiPhotoId.value, calibrationId: aiCalibrationId.value || null, hint: aiHint.value
      })
    });
    aiProvider.value = result.proposal.provider;
    notice.value = `已生成照片提案（${result.applied} 条变更），等待人工审批。`;
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function generatePatchProposal() {
  aiBusy.value = true; aiError.value = '';
  try {
    const result = await apiRequest(`${base.value}/ai/js-patches`, {
      method: 'POST',
      body: JSON.stringify({
        sceneId: sceneId.value || 'default', baseVersion: aiBaseVersion.value,
        targetFile: aiPatchFile.value, hint: aiHint.value
      })
    });
    aiProvider.value = result.proposal.provider;
    notice.value = '已生成 JS 补丁草稿，请逐条核对 diff 后再审批。';
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function approvePatch(proposal) {
  const result = await apiRequest(
    `${base.value}/ai/js-patches/${encodeURIComponent(proposal.id)}/approve`, { method: 'POST' });
  notice.value = `补丁已应用到 ${result.targetFile}，页面即将重载以加载新的场景脚本。`;
  await loadProposals();
  // 场景资源解析结果变化，引擎全局不可热换；刷新后由 capabilities 下发新的 layoutUrl。
  window.setTimeout(() => window.location.reload(), 900);
}

async function decideProposal(proposal, approve) {
  aiBusy.value = true; aiError.value = '';
  try {
    if (approve && proposal.proposalType === 'js-patch') {
      await approvePatch(proposal);
      return;
    }
    if (approve) {
      const result = await apiRequest(
        `${base.value}/ai/proposals/${encodeURIComponent(proposal.id)}/approve?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
        { method: 'POST' });
      notice.value = `提案已批准，生成 ${result.info.version}。`;
      await loadVersions();
      await selectVersion(result.info);
    } else {
      await apiRequest(`${base.value}/ai/proposals/${encodeURIComponent(proposal.id)}/reject`, { method: 'POST' });
      notice.value = '提案已拒绝。';
    }
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function loadProposals() {
  const token = generation;
  try {
    const list = await apiRequest(
      `${base.value}/ai/proposals?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    if (token !== generation) return;
    proposals.value = list;
  } catch {
    if (token !== generation) return;
    proposals.value = [];
  }
}

async function loadAiContext() {
  const token = generation;
  try {
    const [assets, records] = await Promise.all([
      apiRequest(`${base.value}/assets`).catch(() => []),
      apiRequest(`${base.value}/photo-calibrations?sceneId=${encodeURIComponent(sceneId.value || 'default')}`)
        .catch(() => [])
    ]);
    if (token !== generation) return;
    photoAssets.value = (Array.isArray(assets) ? assets : []).filter(item => item.kind === 'photo');
    calibrations.value = Array.isArray(records) ? records : [];
    aiPhotoId.value = '';
    aiCalibrationId.value = '';
  } catch {
    if (token !== generation) return;
    photoAssets.value = [];
    calibrations.value = [];
  }
}

async function loadSceneContext() {
  const token = generation;
  await loadVersions();
  if (token !== generation) return;
  const published = versions.value.find(item => item.status === 'published');
  const latest = published || versions.value[0];
  if (latest) await selectVersion(latest);
  else await loadBindings();
  if (token !== generation) return;
  aiBaseVersion.value = latest ? latest.version : '';
  await loadProposals();
}

function onScenePick() {
  // 选择已有场景立即切换；「＋新建场景…」需要先填名字，再走同一个切换入口。
  if (!creatingScene.value) switchScene();
}

async function switchScene() {
  if (creatingScene.value) {
    const name = newSceneName.value.trim();
    if (!NEW_SCENE_PATTERN.test(name)) {
      error.value = '新场景名需以字母或数字开头，仅含小写字母、数字、点、下划线或短横线，最长 64 位。';
      return;
    }
    requestedScene.value = name;
    if (!sceneIds.value.includes(name)) sceneIds.value.push(name);
  }
  if (sceneBusy.value || !requestedScene.value || sceneId.value === requestedScene.value) return;
  switchingScene.value = true;
  clearMessages();
  invalidatePendingRequests();
  sceneId.value = requestedScene.value;
  job.value = null;
  report.value = null;
  versions.value = [];
  selectedVersion.value = '';
  sceneDocument.value = null;
  editing.value = null;
  bindings.value = [];
  bindingRows.value = [];
  summary.value = null;
  proposals.value = [];
  aiBaseVersion.value = '';
  photoAssets.value = [];
  calibrations.value = [];
  aiPhotoId.value = '';
  aiCalibrationId.value = '';
  aiLogLatest.value = null;
  aiAskError.value = '';
  try {
    await Promise.all([loadSceneContext(), loadSceneIds(), loadAiContext(), loadAiLogLatest()]);
    // 新建场景还没有版本，/scenes/ids 不会返回它，本地保留以免下拉丢项。
    if (!sceneIds.value.includes(sceneId.value)) sceneIds.value.push(sceneId.value);
    newSceneName.value = '';
  } catch (exception) {
    error.value = exception.message;
  } finally {
    switchingScene.value = false;
  }
}

async function loadSceneIds() {
  const token = generation;
  try {
    // 只取场景 ID，不再为了下拉列表拉取全部场景的全部版本。
    const existing = await apiRequest(`${base.value}/scenes/ids`);
    if (token !== generation) return;
    // 兼容旧服务端（版本摘要数组）与新端点（ID 字符串数组）。
    const ids = existing.map(item => typeof item === 'string' ? item : item?.sceneId).filter(Boolean);
    sceneIds.value = [...new Set(['default', ...ids])];
  } catch {
    if (token !== generation) return;
    sceneIds.value = ['default'];
  }
}

watch(photoVisible, visible => {
  if (!visible && activeTab.value === 'photo') activeTab.value = 'import';
});
onMounted(() => {
  Promise.all([loadSceneContext(), loadSceneIds(), loadAiContext(), loadAiConfig(), loadAiVendors(), loadAiLogLatest()])
    .catch(exception => {
      error.value = exception.message;
    });
});
</script>

<style scoped>
.scene-picker { display: flex; align-items: flex-end; flex-wrap: wrap; gap: 10px; margin-bottom: 10px; }
.modeling-page { min-height: 100%; background: #f3f6f8; color: #29414d; }
.modeling-page main { max-width: 1280px; margin: 0 auto; padding: 28px 24px 64px; }
.title-row { display: flex; justify-content: space-between; gap: 16px; align-items: flex-start; }
.eyebrow { font-size: 11px; letter-spacing: .18em; text-transform: uppercase; color: #7b8f99; }
h1 { margin: 6px 0 6px; font-size: 26px; }
.subtitle { margin: 0; max-width: 760px; color: #5b7280; font-size: 13px; line-height: 1.7; }
.badge-row { display: flex; gap: 8px; flex-wrap: wrap; }
.badge { border-radius: 999px; padding: 2px 10px; font-size: 12px; border: 1px solid #d8e1e5; background: #fff; }
.badge.ok { color: #15803d; border-color: #bbe3c8; background: #f0fbf4; }
.badge.warn { color: #b45309; border-color: #f0d9a8; background: #fffaf0; }
.badge.bad { color: #b91c1c; border-color: #f3c1c1; background: #fff5f5; }
.tabs { display: flex; gap: 8px; margin: 20px 0 16px; }
.tabs button { border: 1px solid #d8e1e5; background: #fff; border-radius: 8px; padding: 8px 18px; cursor: pointer; font-size: 13px; }
.tabs button.on { border-color: #247d91; color: #247d91; box-shadow: 0 0 0 2px rgba(36,125,145,.12); }
.alert { border-radius: 8px; padding: 10px 14px; font-size: 13px; margin: 0 0 14px; }
.alert.error { background: #fff5f5; border: 1px solid #f3c1c1; color: #b91c1c; }
.alert.ok { background: #f0fbf4; border: 1px solid #bbe3c8; color: #15803d; }
.alert.warn { background: #fffaf0; border: 1px solid #f0d9a8; color: #b45309; }
.layout { display: grid; gap: 16px; }
.layout.two-col { grid-template-columns: 320px 1fr; align-items: start; }
.card { background: #fff; border: 1px solid #e3eaee; border-radius: 12px; overflow: hidden; }
.card.modal { grid-column: 1 / -1; border-color: #247d91; }
.card-head { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 14px 18px; border-bottom: 1px solid #eef2f4; }
.card-head h2 { margin: 0; font-size: 15px; }
.card-body { padding: 16px 18px; }
.upload-row { display: flex; flex-wrap: wrap; gap: 12px; align-items: flex-end; }
.field { display: flex; flex-direction: column; gap: 4px; font-size: 12px; color: #5b7280; }
.field.inline input, .field.inline select { min-width: 150px; padding: 7px 10px; border: 1px solid #d8e1e5; border-radius: 7px; font-size: 13px; }
.field input, .field select { padding: 7px 10px; border: 1px solid #d8e1e5; border-radius: 7px; font-size: 13px; }
button { font-family: inherit; }
button.primary { border: 1px solid #247d91; background: #247d91; color: #fff; border-radius: 7px; padding: 8px 16px; font-size: 13px; cursor: pointer; }
button.primary:disabled { opacity: .45; cursor: not-allowed; }
button.ghost { border: 1px solid #d8e1e5; background: #fff; border-radius: 7px; padding: 7px 14px; font-size: 13px; cursor: pointer; }
button.link { border: none; background: none; color: #247d91; cursor: pointer; padding: 0 6px; font-size: 13px; }
button.link.danger { color: #b91c1c; }
button.link:disabled { color: #9fb0b8; cursor: not-allowed; }
.actions { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-top: 14px; }
.check { font-size: 12px; color: #5b7280; display: flex; gap: 6px; align-items: center; }
.progress { height: 8px; border-radius: 999px; background: #eef2f4; overflow: hidden; }
.progress i { display: block; height: 100%; background: #247d91; transition: width .3s; }
.hint { font-size: 12px; color: #7b8f99; line-height: 1.7; }
.metric-row { display: flex; gap: 22px; flex-wrap: wrap; margin-bottom: 16px; }
.metric { display: flex; flex-direction: column; }
.metric b { font-size: 20px; }
.metric span { font-size: 12px; color: #7b8f99; }
h3 { font-size: 13px; margin: 16px 0 8px; }
.issue-list { list-style: none; padding: 0; margin: 0; display: grid; gap: 6px; }
.issue-list li { display: flex; gap: 10px; align-items: baseline; font-size: 12px; padding: 7px 10px; border-radius: 7px; background: #f7fafb; }
.issue-list li.error { background: #fff5f5; }
.issue-list li.warning { background: #fffaf0; }
.issue-list .code { font-family: ui-monospace, Consolas, monospace; color: #247d91; }
.issue-list .msg { flex: 1; }
.issue-list small { color: #7b8f99; }
.report { margin: 10px 0 0; padding: 12px; background: #0f1e26; color: #cfe3ea; border-radius: 8px; font-size: 11.5px; line-height: 1.6; overflow: auto; max-height: 320px; }
.raw summary { cursor: pointer; font-size: 12px; color: #5b7280; margin-top: 14px; }
.version-list { list-style: none; padding: 0; margin: 0; display: grid; gap: 8px; }
.version-list li { border: 1px solid #e3eaee; border-radius: 9px; padding: 10px 12px; cursor: pointer; }
.version-list li.on { border-color: #247d91; box-shadow: 0 0 0 2px rgba(36,125,145,.12); }
.version-line { display: flex; justify-content: space-between; align-items: center; gap: 8px; }
.version-list small { color: #7b8f99; }
.patch-diff { margin: 10px 0; border: 1px solid #e3eaee; border-radius: 8px; overflow: hidden; }
.patch-file { padding: 7px 10px; background: #f7fafb; font-size: 11.5px; color: #5b7280; }
.patch-row { padding: 8px 10px; border-top: 1px solid #eef2f4; }
.patch-reason { font-size: 11.5px; color: #5b7280; margin-bottom: 6px; }
.patch-row pre { margin: 3px 0; padding: 7px 9px; border-radius: 6px; font-size: 11.5px; line-height: 1.5; white-space: pre-wrap; word-break: break-word; overflow: auto; max-height: 160px; }
.patch-old { background: #fff5f5; color: #9b2c2c; }
.patch-new { background: #f0fbf4; color: #166534; }
.table-wrap { overflow: auto; max-height: 460px; border: 1px solid #eef2f4; border-radius: 9px; }
table { width: 100%; border-collapse: collapse; font-size: 12.5px; }
th, td { text-align: left; padding: 8px 10px; border-bottom: 1px solid #eef2f4; vertical-align: middle; }
th { background: #f7fafb; font-weight: 600; color: #5b7280; position: sticky; top: 0; }
td input, td select { width: 100%; padding: 5px 8px; border: 1px solid #d8e1e5; border-radius: 6px; font-size: 12.5px; }
.actions-cell { white-space: nowrap; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.form-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 12px; }
.ai-section { border: 1px solid #e3eaee; border-radius: 9px; background: #fbfdfe; padding: 12px 14px; margin: 14px 0; }
.ai-section-head { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.ai-section-head h3 { margin: 0; }
.ai-section .form-grid { margin-top: 10px; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); }
.ai-section .field input:disabled { background: #f2f5f7; color: #7b8f99; }
.vendor-note { margin: 8px 0 0; }
.check-row { display: flex; gap: 18px; flex-wrap: wrap; margin-top: 10px; }
.check-row .check input { accent-color: #247d91; }
.ai-test-feedback { margin: 10px 0 0; padding: 8px 12px; border-radius: 7px; font-size: 12.5px; line-height: 1.6; border: 1px solid #d8e1e5; background: #f4f8fb; color: #29414d; word-break: break-word; }
.ai-test-feedback.ok { background: #f0fbf4; border-color: #bbe3c8; color: #15803d; }
.ai-test-feedback.warn { background: #fff5f5; border-color: #f3c1c1; color: #b91c1c; }
.ai-test-feedback.pending { background: #eff6ff; border-color: #bfdbfe; color: #1d4ed8; }
.quick-questions { display: flex; gap: 8px; flex-wrap: wrap; margin: 10px 0 0; }
.quick-questions button { padding: 5px 10px; font-size: 12px; }
.field.inline.grow { flex: 1; min-width: 260px; }
.field.inline.grow input { width: 100%; }
.photo-upload { margin-top: 10px; }
.answer-list { display: grid; gap: 10px; margin-top: 12px; }
.answer-item { margin-top: 10px; }
.log-path { margin: 6px 0 0; word-break: break-all; }
.log-dir-row { margin-top: 12px; }
.dir-picker-overlay { position: fixed; inset: 0; z-index: 60; background: rgba(15,30,38,.45); display: flex; align-items: center; justify-content: center; padding: 24px; }
.dir-picker { width: min(560px, 100%); max-height: 80vh; display: flex; flex-direction: column; gap: 10px; background: #fff; border-radius: 12px; padding: 16px 18px; box-shadow: 0 18px 48px rgba(15,30,38,.3); }
.dir-picker-head { display: flex; justify-content: space-between; align-items: center; font-size: 14px; }
.dir-list { list-style: none; margin: 0; padding: 6px; border: 1px solid #e3eaee; border-radius: 8px; overflow: auto; min-height: 160px; max-height: 320px; }
.dir-entry { display: block; width: 100%; text-align: left; border: none; background: none; padding: 6px 8px; border-radius: 6px; font-size: 13px; color: #29414d; cursor: pointer; }
.dir-entry:hover { background: #f0fbf4; color: #247d91; }
.answer-item { border: 1px solid #e3eaee; border-radius: 8px; padding: 10px 12px; background: #fff; }
.answer-line { display: flex; justify-content: space-between; gap: 10px; align-items: center; font-size: 13px; }
.answer-text { margin: 8px 0 6px; font-size: 13px; line-height: 1.8; white-space: pre-wrap; color: #29414d; }
.ok-text { color: #15803d; }
.warn-text { color: #b45309; }
code { font-family: ui-monospace, Consolas, monospace; background: #eef2f4; border-radius: 4px; padding: 1px 4px; font-size: 11.5px; }
@media (max-width: 900px) { .layout.two-col { grid-template-columns: 1fr; } }
</style>
