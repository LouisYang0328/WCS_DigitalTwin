import assert from 'node:assert/strict';
import { createEngineLoader } from '../web/src/engine/script-loader.js';

const events = [];
let painted;
const start = createEngineLoader({
  afterPaint: () => new Promise(resolve => { painted = resolve; }),
  scripts: () => ['three', 'layout', 'engine'],
  inject: async src => { events.push(src); },
  ready: () => true
});
const first = start();
assert.equal(start(), first, 'Concurrent callers share the same startup');
assert.deepEqual(events, [], 'Do not load before the UI paints');
painted();
await first;
assert.deepEqual(events, ['three', 'layout', 'engine']);
await start();
assert.equal(events.length, 3, 'Do not inject scripts more than once');

const attempted = [];
const failing = createEngineLoader({
  afterPaint: async () => {},
  scripts: () => ['three', 'layout', 'engine'],
  inject: async src => {
    attempted.push(src);
    if (src === 'layout') throw new Error('missing layout');
  },
  ready: () => true
});
await assert.rejects(failing(), /missing layout/);
assert.deepEqual(attempted, ['three', 'layout'], 'Do not run scripts after a failed dependency');

const unbound = createEngineLoader({
  afterPaint: async () => {}, scripts: () => ['engine'],
  inject: async () => {}, ready: () => false
});
await assert.rejects(unbound(), /未完成初始化/);
console.log('PASS: deferred, shared, ordered startup; failed dependencies and unbound engine.');
