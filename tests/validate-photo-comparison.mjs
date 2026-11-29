import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { comparisonCamera, makeProjectionCamera } from '../web/src/components/modeling/photo-comparison-renderer.js';

const require = createRequire(import.meta.url);
const THREE = require('../assets/three.min.js');
const width = 1920;
const height = 1080;
const intrinsics = { fx: 992, fy: 799, skew: 21, cx: 904, cy: 609, width, height };
const pose = { convention: 'opencv-world-to-camera', rotation: [0, -1, 0, 1, 0, 0, 0, 0, 1], translation: [1.5, -3, 2] };
const camera = { intrinsics, pose, distortion: { model: 'none', coefficients: [] } };
const world = new THREE.Vector3(4, 2.25, 8);
const [x, y, z] = [-0.75, 1, 10]; // R*world+t in OpenCV camera coordinates
const u = (intrinsics.fx * x + intrinsics.skew * y) / z + intrinsics.cx;
const v = intrinsics.fy * y / z + intrinsics.cy;

for (const convention of ['opencv-world-to-camera', 'opencv-camera-to-world']) {
  const calibrated = comparisonCamera({ ...camera, pose: { ...pose, convention } }, width, height);
  const ndc = world.clone().project(makeProjectionCamera(THREE, calibrated, 0.02, 100));
  assert.ok(Math.abs((ndc.x + 1) * width / 2 - u) < 1e-8);
  assert.ok(Math.abs((1 - ndc.y) * height / 2 - v) < 1e-8);
}

assert.throws(() => comparisonCamera({ ...camera, pose: { ...pose, mirrored: true } }, width, height), /位姿无效/);
assert.throws(() => comparisonCamera({ ...camera, distortion: { model: 'brown-conrady', coefficients: [0.2] } }, width, height), /去畸变/);
assert.throws(() => comparisonCamera(camera, height, width), /尺寸/);
console.log('PASS: r149 uses calibrated camera rotation, translation, focal lengths, principal point and skew.');
