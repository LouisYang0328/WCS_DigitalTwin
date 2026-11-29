/* Run with the gateway active: node tests/validate-ai-log.cjs <baseUrl>
 * 端到端冒烟：项目问答对话 txt 日志（按天分文件、只展示最新一条）与日志目录清单。
 * 用一个不存在的项目编码，只会在隔离数据根下生成 data/projects/{code}/log/，结束时删除。
 * 强制 Ai__Enabled=false 由调用方保证，不会发起真实模型调用。
 */
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const platformAuth = require('./platform-auth.cjs');

const baseUrl = (process.env.S7_GATEWAY_URL || process.argv[2] || 'http://127.0.0.1:5080').replace(/\/$/, '');
const code = `logsmoke${Date.now().toString(36)}`;
const base = `/api/projects/${code}/ai`;

async function request(url, options = {}) {
  const response = await fetch(baseUrl + url, {
    ...options,
    headers: { 'Content-Type': 'application/json', ...(options.headers || {}) }
  });
  let body = null;
  try { body = await response.json(); } catch (_) { body = null; }
  return { status: response.status, body };
}

async function main() {
  const anonymous = await request(`${base}/log/latest`);
  assert.equal(anonymous.status, 401, '对话日志接口必须登录后才能读取');
  await platformAuth.login(baseUrl);

  const before = await request(`${base}/log/latest`);
  assert.equal(before.status, 200, `读取最新一条：HTTP ${before.status}`);
  assert.ok(before.body.directory.replace(/\\/g, '/').endsWith(`/projects/${code}/log`),
    `默认日志目录应在项目文件夹下：${before.body.directory}`);
  assert.equal(before.body.entry, null, '还没有提问时没有对话记录');

  const asked = await request(`${base}/ask`, {
    method: 'POST',
    body: JSON.stringify({ question: '本项目有多少台堆垛机？', sceneId: 'default' })
  });
  assert.equal(asked.status, 200, `提问：HTTP ${asked.status} ${JSON.stringify(asked.body)}`);
  assert.equal(asked.body.source, 'offline', '网关被强制离线，问答必须走离线统计');
  assert.ok(asked.body.loggedAt, '问答响应返回日志写入时间');

  const after = await request(`${base}/log/latest`);
  assert.equal(after.status, 200);
  assert.match(after.body.file, /^ask-\d{4}-\d{2}-\d{2}\.txt$/, '日志文件按天命名');
  assert.equal(after.body.entry.question, '本项目有多少台堆垛机？', '最新一条是刚才的问题');
  assert.equal(after.body.entry.source, 'offline');
  assert.equal(after.body.entry.sceneId, 'default');
  assert.equal(after.body.entry.actor, 'sa', '日志记录提问人');
  assert.ok(after.body.entry.answer.includes('堆垛机'), `离线回答应写入日志：${after.body.entry.answer}`);

  const text = fs.readFileSync(path.join(after.body.directory, after.body.file), 'utf8');
  assert.ok(text.includes('问：本项目有多少台堆垛机？') && text.includes('答：'),
    'txt 文件必须包含纯文本的问题与回答');
  assert.ok(text.includes('用户=sa') && text.includes('来源=offline'), 'txt 文件头包含来源、耗时与用户');

  const empty = await request(`${base}/ask`, { method: 'POST', body: JSON.stringify({ question: '   ' }) });
  assert.equal(empty.status, 400, '空问题返回 400');

  // 第二次提问后只展示最新一条。
  await request(`${base}/ask`, { method: 'POST', body: JSON.stringify({ question: '楼层对象分布？', sceneId: 'default' }) });
  const latest = await request(`${base}/log/latest`);
  assert.equal(latest.body.entry.question, '楼层对象分布？', '对话日志只展示最新一条');
  assert.equal((fs.readFileSync(path.join(latest.body.directory, latest.body.file), 'utf8').match(/问：/g) || []).length, 2,
    'txt 文件保留当天的全部记录');

  // 文件夹选择清单：Workbench 下返回子文件夹名，Runtime 下整组 404。
  const dirs = await request(`${base}/config/log/dirs?path=${encodeURIComponent(path.dirname(after.body.directory))}`);
  assert.ok(dirs.status === 404 || (dirs.status === 200 && Array.isArray(dirs.body.directories) && !('files' in dirs.body)),
    `目录清单只列文件夹：HTTP ${dirs.status} ${JSON.stringify(dirs.body)}`);

  fs.rmSync(path.resolve(after.body.directory, '..'), { recursive: true, force: true });
  console.log(`PASS: 项目问答对话日志按天写入 txt、页面只读回最新一条（项目 ${code} 已清理）。`);
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
