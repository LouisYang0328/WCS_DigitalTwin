'use strict';

const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { login } = require('./platform-auth.cjs');
const fixture = require('./fixtures/modeling/scene-valid.json');

async function main() {
  const base = new URL(process.env.S7_GATEWAY_URL);
  const workerToken = process.env.Modeling__WorkerToken;
  assert.equal(base.hostname, '127.0.0.1');
  assert.equal(process.env.WCS_TEST_MODELING_DB, process.env.MySql__Database);
  assert.match(process.env.WCS_TEST_MODELING_DB, /^wcs_modeling_[a-f0-9]{12}$/);
  assert.ok(workerToken, 'Test runner must configure a temporary worker token');
  await login(base.href);

  async function request(method, path, expected, body, token) {
    const headers = {};
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    if (token) headers['X-Model-Worker-Token'] = token;
    const response = await fetch(new URL(path, base), {
      method, headers, body: body === undefined ? undefined : JSON.stringify(body),
      signal: AbortSignal.timeout(5000)
    });
    const text = await response.text();
    assert.equal(response.status, expected, `${method} ${path}: ${text}`);
    return { data: text ? JSON.parse(text) : null, location: response.headers.get('location') };
  }

  const model = '/api/projects/default/modeling';
  const worker = '/api/modeling/worker';
  const workerName = 'workflow-smoke';
  const sceneId = `p2-workflow-${randomBytes(6).toString('hex')}`;
  const document = structuredClone(fixture);
  document.sceneId = sceneId;
  document.objects[0].yawDeg = 0.8; // 确保离线轴对齐规则能产生提案。
  await request('POST', `${worker}/claim`, 404, { worker: workerName });
  await request('POST', `${worker}/claim`, 204, { worker: workerName }, workerToken);
  await request('POST', `${model}/jobs`, 400, { kind: 'photo.unknown' });
  await request('POST', `${model}/photo-jobs`, 400, {});

  async function createAndClaimJob() {
    const job = await request('POST', `${model}/jobs`, 201, { kind: 'dxf.parse', input: { unit: 'mm' } });
    assert.equal(job.location, `${model}/jobs/${job.data.id}`);
    assert.equal(job.data.status, 'queued');
    const claim = await request('POST', `${worker}/claim`, 200, { worker: workerName }, workerToken);
    assert.equal(claim.data.id, job.data.id);
    assert.equal(claim.data.status, 'running');
    assert.deepEqual(JSON.parse(claim.data.inputJson), { unit: 'mm' });
    assert.equal(claim.data.assetUrl, null);
    return job.data.id;
  }

  const badJob = await createAndClaimJob();
  const rejected = await request('POST', `${worker}/jobs/${badJob}/result`, 200, {
    worker: workerName, output: { sceneDocument: { schemaVersion: 999 } }
  }, workerToken);
  assert.equal(rejected.data.job.status, 'failed');
  assert.equal(rejected.data.validation.status, 'fail');
  assert.equal(JSON.parse(rejected.data.job.error).code, 'SCENE_VALIDATION_FAILED');
  assert.equal(rejected.data.job.hasOutput, false);
  await request('POST', `${model}/import`, 409, { jobId: badJob });

  const blockedJob = await createAndClaimJob();
  await request('POST', `${worker}/jobs/${blockedJob}/result`, 200, {
    worker: workerName, output: { sceneDocument: document, quality: { blocking: true } }
  }, workerToken);
  const blocked = await request('POST', `${model}/import`, 422, { jobId: blockedJob });
  assert.equal(blocked.data.quality.blocking, true);

  const readyJob = await createAndClaimJob();
  const done = await request('POST', `${worker}/jobs/${readyJob}/result`, 200, {
    worker: workerName, output: { sceneDocument: document, quality: { blocking: false } }
  }, workerToken);
  assert.equal(done.data.job.status, 'succeeded');
  assert.equal(done.data.discarded, false);
  const imported = await request('POST', `${model}/import`, 201, { jobId: readyJob });
  assert.equal(imported.data.info.sourceJobId, readyJob);
  const version = imported.data.info.version;
  const query = `sceneId=${sceneId}`;
  assert.equal(imported.location, `${model}/scenes/${version}?${query}`);
  const status = await request('GET', `${model}/bindings/summary?${query}&version=${version}`, 200);
  assert.equal(status.data.summary.crossFloorUnbound.length, 1);
  const publish = `${model}/scenes/${version}/publish?${query}`;
  const unready = await request('POST', `${publish}&allowUnbound=true`, 409);
  assert.equal(unready.data.summary.crossFloorUnbound.length, 1);
  const craneId = encodeURIComponent(document.objects.find(item => item.floor === '*').id);
  const bound = await request('PUT', `${model}/bindings/${craneId}?${query}`, 200, {
    businessCode: 'TC01', protocol: 's7', gatewayId: 'fixture-plc', status: 'confirmed'
  });
  assert.equal(bound.data.summary.crossFloorUnbound.length, 0);
  const expected = await request('POST', `${publish}&allowUnbound=true&expectPublished=wrong`, 409);
  assert.deepEqual([expected.data.expected, expected.data.published], ['wrong', '']);
  await request('POST', publish, 409); // 其余静态对象仍需显式确认。
  const published = await request('POST', `${publish}&allowUnbound=true`, 200);
  assert.equal(published.data.info.status, 'published');

  const proposal = await request('POST', `${model}/ai/proposals`, 201, { sceneId, baseVersion: version });
  assert.equal(proposal.data.proposal.status, 'pending');
  assert.equal(proposal.data.applied, 1);
  assert.equal(proposal.location, `${model}/ai/proposals/${proposal.data.proposal.id}`);
  const approval = await request('POST', `${proposal.location}/approve?${query}`, 201);
  assert.equal(approval.data.proposal.resultVersion, approval.data.info.version);
  await request('POST', `${proposal.location}/approve?${query}`, 409);
  const template = await request('POST', `${model}/scenes/import-template?sceneId=${sceneId}-template`, 201);
  assert.ok(template.data.info.objectCount > 0);
  console.log('PASS: Modeling HTTP job/worker, imports, binding and publish gates, and offline AI approval contracts.');
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
