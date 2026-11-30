/* AI 辅助建模链路契约回归（不发起真实模型调用）。
 *
 * 守护：
 *  1. 仓库配置默认离线、无密钥、默认模型是当前在售且支持视觉的 deepseek-flash；
 *  2. 多厂商中立 provider、Vision 内联 base64、JS 补丁审批门禁；
 *  3. 按项目可配置 网址 / 模型 / Key，Key 只存服务端且只回 sk-****尾号；
 *  4. 项目问答有结构化统计上下文，离线只答可确定问题，在线禁止编造；
 *  5. 前端可配置、可问答、可直接上传照片，且保存后局部刷新 capabilities.ai。
 *
 * Run with: node tests/validate-ai-provider.mjs
 */
'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');
const read = relative => fs.readFileSync(path.join(root, relative), 'utf8');

const settings = JSON.parse(read('backend/WcsGateway/appsettings.json'));
const ai = settings.Ai;
assert.equal(ai.Enabled, false, '仓库配置必须默认关闭外部模型调用');
assert.equal(ai.ApiKey, '', '仓库配置不得携带密钥');
assert.equal(ai.Model, 'deepseek-flash', '默认模型必须是当前在售且支持视觉的模型');
assert.ok(!['deepseek-chat', 'deepseek-reasoner'].includes(ai.Model), '已下线的模型名不能再用');
for (const key of ['Provider', 'Endpoint', 'VisionModel', 'SupportsVision', 'SupportsJsonMode',
  'MaxImageBytes', 'TimeoutSeconds', 'MaxChanges']) {
  assert.ok(Object.hasOwn(ai, key), `Ai 配置缺少 ${key}`);
}
assert.ok(ai.MaxImageBytes > 0 && ai.MaxImageBytes <= 32 * 1024 * 1024,
  '内联图片上限需在模型服务允许范围内');

const provider = read('backend/WcsGateway/Modeling/AiProposals.cs');
assert.match(provider, /class OpenAiCompatibleProposalProvider/, '模型提供方必须供应商中立');
assert.match(provider, /\["type"\]\s*=\s*"image_url"/, 'Vision 请求必须走 image_url 内容块');
assert.match(provider, /SupportsJsonMode/, '本地推理服务可关闭 JSON mode');
assert.match(provider, /SupportsVision/, '必须声明是否支持图片输入');
assert.match(provider, /public AiOptions Clone\(\)/, '按项目解析必须复制配置而非改全局单例');
assert.match(provider, /bool jsonMode = true/, '问答/测试可关闭 JSON 强制输出');

// ---- 按项目 AI 配置存储、脱敏与解析 ----
const configStore = read('backend/WcsGateway/Modeling/AiProjectConfig.cs');
assert.match(configStore, /class AiProjectConfigStore/, '必须存在按项目 AI 配置存储');
assert.match(configStore, /ai-config\.json/, '配置落在项目数据目录');
assert.match(configStore, /MaskApiKey/, 'Key 必须脱敏');
assert.match(configStore, /key\[\^4\.\.\]/, '脱敏必须保留尾号');
assert.match(configStore, /apiKeyMasked/, '响应必须回脱敏 Key');
assert.match(configStore, /hasApiKey/, '响应必须回是否已配置密钥');
assert.ok(!configStore.includes('apiKey = options.ApiKey'), '任何响应都不得回显原始 Key');
assert.match(configStore, /ClearApiKey/, '必须支持清除密钥');
assert.match(configStore, /Merge\(globalOptions, next\)\.Validate\(\)/, '保存前必须校验合并后的配置');
assert.match(configStore, /class AiProviderFactory/, '必须按项目解析 provider');
assert.match(configStore, /Capabilities\(AiOptions options\)/, 'capabilities.ai 只能有一处生成');
assert.match(configStore, /File\.Move\(temporary, target, true\)/, '配置需原子写入');

const services = read('backend/WcsGateway/Configuration/ModelingServices.cs');
assert.match(services, /AddSingleton<AiProviderFactory>\(\)/, '必须注册按项目解析工厂');
assert.match(services, /AddSingleton<AiAskService>\(\)/, '必须注册项目问答服务');
assert.match(services, /TimeSpan\.FromSeconds\(180\)/, 'HTTP 客户端超时不能被全局配置截断');

// ---- 提案端点与 capabilities ----
const endpoints = read('backend/WcsGateway/Api/ModelingEndpoints.cs');
const aiWorkflow = read('backend/WcsGateway/Modeling/AiModelingService.cs');
assert.match(endpoints, /MapPost\("\/ai\/vision-proposals"/, '照片 Vision 端点必须注册');
assert.match(endpoints, /MapPost\("\/ai\/js-patches"/, 'JS 补丁生成端点必须注册');
assert.match(endpoints, /MapPost\("\/\{id\}\/approve"/, 'JS 补丁审批端点必须注册');
assert.match(endpoints, /ManageProjects\)\.RequireWorkbench/, '补丁审批必须 manage:projects + Workbench');
assert.match(aiWorkflow, /PhotoDataUrl\(path, ai\.MaxImageBytes\)/, '照片按配置上限读取');
assert.ok(aiWorkflow.includes('data:{mime};base64,'), '图片必须内联 base64，不用公网 URL');
assert.match(aiWorkflow, /JsPatchValidator\.Validate\(patch, current\)/,
  '审批时必须重新校验补丁，不能只信任生成时的结果');
assert.match(endpoints, /AiModelingService ai/, 'AI 端点委派到建模服务');
assert.match(aiWorkflow, /AiProviderFactory aiFactory/, 'AI 建模服务必须按项目解析配置');
assert.match(aiWorkflow, /var ai = runtime\.Options/, 'Vision 流程使用按项目解析出的配置');

const capabilities = read('backend/WcsGateway/Api/ProjectEndpoints.cs');
assert.match(capabilities, /AiProviderFactory aiFactory/, 'capabilities 必须按项目解析 AI 状态');
assert.match(capabilities, /AiProjectConfigStore\.Capabilities\(aiOptions\)/, 'capabilities.ai 走唯一生成处');
assert.ok(!/ApiKey/.test(capabilities), 'capabilities 不能引用或回显密钥');

// ---- 配置端点与项目问答 ----
const configApi = read('backend/WcsGateway/Api/AiConfigEndpoints.cs');
assert.match(configApi, /MapGet\("\/config"/, '配置读取端点必须注册');
assert.match(configApi, /MapPut\("",/, '配置保存端点必须注册');
assert.match(configApi, /MapPost\("\/test"/, '连通性测试端点必须注册');
assert.match(configApi, /MapPost\("\/ask"/, '项目问答端点必须注册');
assert.match(configApi, /ManageProjects\)\.RequireWorkbench\(\)/, '配置写入必须 manage:projects + Workbench');
assert.match(configApi, /jsonMode: false/, '问答与连通性测试不能强制 JSON 输出');
assert.ok(!configApi.includes('options.ApiKey'), '配置端点响应不得回显密钥');

const ask = read('backend/WcsGateway/Modeling/AiAskService.cs');
assert.match(ask, /BuildContextAsync/, '问答必须先构建结构化项目上下文');
assert.match(ask, /\["byKind"\]/, '上下文必须含对象分类统计');
assert.match(ask, /OfflineAnswer/, '离线必须能回答数量类问题');
assert.match(ask, /不得编造设备数量/, '系统提示必须禁止模型编造数据');
assert.match(ask, /objects\.byKind\.crane/, '离线堆垛机答案必须引用统计字段');
assert.match(ask, /question\.Length > 500/, '问题长度必须限制');
assert.match(ask, /jsonMode: false/, '问答走自然语言而非 JSON 模式');
assert.match(ask, /TemplateSceneLoader/, '数据库暂无场景版本时问答必须回退模板等价场景');
assert.match(endpoints, /MapPost\("\/scenes\/import-template"/, '必须支持从模板导入基线场景草稿');

assert.match(read('backend/WcsGateway/Program.cs'), /MapAiConfigEndpoints\(\)/, '新端点必须注册到路由');
assert.match(read('.gitignore'), /ai-config\.json/, '含密钥的项目配置必须 gitignore');

// ---- 前端 ----
const view = read('web/src/views/ModelingView.vue');
assert.match(view, /aiCapabilities\.supportsVision/, '前端按能力禁用照片提案');
assert.match(view, /aiCapabilities\.supportsJsPatch/, '前端按能力禁用补丁提案');
assert.match(view, /can\('manage:projects'\)/, '补丁审批按钮需要项目管理权限');
assert.match(view, /proposal\.patch\.replacements/, '补丁必须展示 diff 预览');
assert.match(view, /aiConfigForm\.endpoint/, '前端可配置服务商网址');
assert.match(view, /aiConfigForm\.model/, '前端可配置模型');
assert.match(view, /aiConfigForm\.apiKey/, '前端可配置 Key');
assert.match(view, /aiConfig\.apiKeyMasked/, 'Key 只展示脱敏值');
assert.match(view, /aiConfig\.hasApiKey \?/, '已配置时提示留空即不修改');
assert.ok(!/v-model="aiConfig\.apiKey"/.test(view), '脱敏值不能回填进输入框');
assert.match(view, /canEditAiConfig/, '配置写入受权限与运行模式约束');
assert.match(view, /project\.capabilities\.ai = result\.capabilities/, '保存后局部刷新能力');
assert.match(view, /\/ai\/ask/, '前端必须调用项目问答');
assert.match(view, /quickQuestions/, '提供快捷问题');
assert.match(view, /uploadAiPhoto/, 'AI 页签必须能直接上传照片');
assert.match(view, /form\.append\('kind', 'photo'\)/, '上传走照片资产类型');
assert.match(view, /!photoAssets\.length/, '照片资产必须有空态提示');
assert.match(view, /body: form/, '照片上传走统一请求层 FormData');

// ---- 国内主流服务商目录（后端唯一来源，前端下拉联动） ----
const vendors = read('backend/WcsGateway/Modeling/AiVendors.cs');
assert.match(vendors, /static class AiVendors/, '必须有服务商目录唯一来源');
for (const id of ['deepseek', 'qwen', 'zhipu', 'kimi', 'volcengine', 'hunyuan', 'custom']) {
  assert.match(vendors, new RegExp(`new\\("${id}"`), `目录缺少服务商 ${id}`);
}
for (const host of ['api.deepseek.com', 'dashscope.aliyuncs.com', 'open.bigmodel.cn',
  'api.moonshot.cn', 'ark.cn-beijing.volces.com', 'api.hunyuan.cloud.tencent.com']) {
  assert.ok(vendors.includes(host), `目录缺少主流服务商地址 ${host}`);
}
assert.ok(!/sk-[A-Za-z0-9]/.test(vendors), '厂商目录不得携带任何密钥');
assert.match(configApi, /MapGet\("\/api\/ai\/vendors"/, '服务商目录端点必须注册');
assert.match(view, /v-model="aiVendorId"/, '服务商必须是下拉选择');
assert.match(view, /applyVendor/, '选择服务商必须联动填充网址与模型');
assert.match(view, /\/api\/ai\/vendors/, '前端必须拉取服务商目录');
assert.match(view, /detectVendor/, '已保存配置必须能识别服务商');
assert.match(vendors, /VisionModels/, '目录必须给出视觉模型候选');
assert.match(configApi, /visionModels = vendor\.VisionModels/, '目录端点必须下发视觉模型候选');
assert.match(view, /<PickOrInput v-model\.trim="aiConfigForm\.model"/, '模型必须是下拉 + 手动输入');
assert.match(view, /<PickOrInput v-model\.trim="aiConfigForm\.visionModel"/, '视觉模型必须是下拉 + 手动输入');
const pick = read('web/src/components/modeling/PickOrInput.vue');
assert.match(pick, /手动输入/, '模型下拉必须保留手动输入出口（型号随厂商演进）');
assert.match(configApi, /AiProjectConfigRequest\? draft/, '试连必须接收表单草稿');
assert.match(configApi, /ResolveDraftAsync/, '试连必须支持未保存的 Key');
assert.match(configStore, /HasOverrides/, '试连需判断草稿是否带字段');
assert.match(configStore, /BuildRecord/, '保存与试连必须共用同一合并逻辑');
assert.match(view, /canTestAi/, '输入 Key 后即可测试，不要求先保存');
assert.ok((view.match(/aiConfigPayload\(\)/g) || []).length >= 3, '保存与试连必须共用同一份表单载荷');
assert.match(view, /ai-test-feedback/, '测试连接与保存状态必须使用独立可见反馈区');
assert.ok(!/\.hint\s*\{[^}]*display\s*:\s*none/i.test(read('assets/css/twin.css')),
  '全局 twin.css 不得再用 .hint { display:none } 隐藏各工作台页面的提示与试连结果');
assert.match(view, /importTemplateScene/, '前端在无版本时应支持从模板载入基线草稿');

// ---- 对话日志：txt 按天截断、只展示最新一条、目录可改可选 ----
const askLog = read('backend/WcsGateway/Modeling/AiAskLog.cs');
assert.match(askLog, /\$"ask-\{day:yyyy-MM-dd\}\.txt"/, '对话日志必须按天分文件（每天截断一次）');
assert.match(askLog, /File\.AppendAllTextAsync/, '对话日志必须以纯文本追加写入');
assert.match(askLog, /public static AiAskLogEntry\? ParseLatest/, '必须能从 txt 解析最新一条');
assert.match(askLog, /回退默认目录/, '自定义目录不可写时必须回退默认目录');
assert.match(askLog, /EnumerateDirectories/, '文件夹选择必须由服务端列出目录');
assert.ok(!/EnumerateFiles|GetFiles\(/.test(askLog), '文件夹选择只列文件夹，不列文件');
assert.match(services, /AddSingleton<AiAskLogStore>\(\)/, '必须注册对话日志存储');
assert.match(ask, /logStore\.AppendAsync/, '每次问答（含失败）必须写入对话日志');
assert.match(ask, /finally[\s\S]{0,400}logStore\.AppendAsync/, '失败与超时也要记日志');
assert.match(configStore, /LogDirectory/, '对话日志目录必须可按项目配置');
assert.match(configStore, /NormalizeLogDirectory/, '日志目录必须是本机绝对路径');
assert.match(configApi, /MapGet\("\/log\/latest"/, '必须提供对话日志最新一条接口');
assert.match(configApi, /MapGet\("\/log\/dirs"/, '文件夹选择必须走服务端目录清单');
assert.match(configApi, /EnsureWritable/, '保存前必须确认日志目录可写');
assert.match(configApi, /OperationCanceledException/, '超时必须给出可读原因而不是 500');
assert.match(view, /\/ai\/log\/latest/, '对话日志必须从 txt 读回而不是只存内存');
assert.ok(!/aiAnswers/.test(view), '页面不再保留内存里的多条问答历史');
assert.ok(!/v-for="\(entry, index\) in aiAnswers"/.test(view), '对话日志只展示最新一条，不渲染列表');
assert.match(view, /aiConfigForm\.logDirectory/, '对话日志目录可修改');
assert.match(view, /\/ai\/config\/log\/dirs/, '前端必须有文件夹选择弹层');
assert.match(view, /恢复默认/, '日志目录必须能恢复默认');
assert.match(read('.gitignore'), /projects\/\*\*\/log\//, '项目目录下的对话日志必须 gitignore');

const readme = read('README.md');
assert.match(readme, /Ai__ApiKey|Ai__Model/, 'README 必须说明多厂商环境变量');
assert.match(readme, /AI 服务配置|ai\/config/, 'README 必须说明前端项目级配置');

console.log('AI 辅助建模链路契约回归通过');
