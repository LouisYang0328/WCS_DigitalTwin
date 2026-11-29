const scripts = [
  '/assets/three.min.js',
  '/assets/js/equipment/rack-model.js',
  '/assets/js/equipment/crane-model.js',
  '/assets/js/equipment/conveyor-model.js',
  '/assets/js/scene/equipment-factories.js',
  '/assets/js/scene/scene-document-loader.js'
];

const legacyConvention = 'opencv-camera-to-world';
const worldToCameraConvention = 'opencv-world-to-camera';

function finiteVector(values, length) {
  return Array.isArray(values) && values.length === length && values.every(Number.isFinite);
}

function isRotation(values) {
  const [a, b, c, d, e, f, g, h, i] = values;
  const determinant = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
  if (Math.abs(determinant - 1) > 1e-4) return false;
  const rows = [values.slice(0, 3), values.slice(3, 6), values.slice(6, 9)];
  return rows.every((left, from) => rows.every((right, to) => {
    const dot = left.reduce((sum, entry, index) => sum + entry * right[index], 0);
    return Math.abs(dot - Number(from === to)) < 1e-4;
  }));
}

export function comparisonCamera(camera, width, height) {
  const intrinsics = camera?.intrinsics;
  const pose = camera?.pose;
  if (!intrinsics || !pose) throw new Error('配准结果缺少相机参数。');
  if (intrinsics.width !== width || intrinsics.height !== height) {
    throw new Error('配准的像素尺寸与当前照片不一致。请使用配准时的照片和显示方向。');
  }
  const { fx, fy, cx, cy, skew = 0 } = intrinsics;
  if (![fx, fy, cx, cy, skew].every(Number.isFinite) || fx <= 0 || fy <= 0) {
    throw new Error('配准结果的相机内参无效。');
  }
  const distortion = camera.distortion;
  if (distortion?.model !== 'none' || distortion.coefficients?.some(value => value !== 0)) {
    throw new Error('此比对需要无畸变或已去畸变的照片。请对去畸变图重新配准。');
  }
  if (![worldToCameraConvention, legacyConvention].includes(pose.convention) ||
      (pose.matrixDirection && pose.matrixDirection !== 'world-to-camera') ||
      pose.mirrored || !finiteVector(pose.rotation, 9) || !finiteVector(pose.translation, 3) ||
      !isRotation(pose.rotation)) {
    throw new Error('配准结果的相机位姿无效。请检查镜像方向和锚点后重新配准。');
  }
  return { fx, fy, cx, cy, skew, width, height, rotation: pose.rotation, translation: pose.translation };
}

export function makeProjectionCamera(THREE, calibrated, near, far) {
  const { rotation, translation, fx, fy, cx, cy, skew, width, height } = calibrated;
  const [r00, r01, r02, r10, r11, r12, r20, r21, r22] = rotation;
  const [tx, ty, tz] = translation;
  // 旧结果把约定标为 camera-to-world，但矩阵内容和新结果一样是 R*world+t。
  // OpenCV 相机的 +Y 向下、+Z 向前，转换成 Three.js 的 +Y 向上、-Z 向前。
  const view = new THREE.Matrix4().set(
    r00, r01, r02, tx,
    -r10, -r11, -r12, -ty,
    -r20, -r21, -r22, -tz,
    0, 0, 0, 1
  );
  const camera = new THREE.PerspectiveCamera();
  camera.near = near;
  camera.far = far;
  camera.matrixAutoUpdate = false;
  camera.matrix.copy(view.invert());
  camera.updateMatrixWorld(true);
  camera.projectionMatrix.set(
    2 * fx / width, -2 * skew / width, 1 - 2 * cx / width, 0,
    0, 2 * fy / height, 2 * cy / height - 1, 0,
    0, 0, -(far + near) / (far - near), -2 * far * near / (far - near),
    0, 0, -1, 0
  );
  camera.projectionMatrixInverse.copy(camera.projectionMatrix).invert();
  return camera;
}

export function imageSize(width, height, largestSide = 1920) {
  const scale = Math.min(1, largestSide / Math.max(width, height));
  return [Math.max(1, Math.round(width * scale)), Math.max(1, Math.round(height * scale))];
}

function appendScript(frameDocument, source, signal) {
  return new Promise((resolve, reject) => {
    const script = frameDocument.createElement('script');
    const stop = () => {
      script.remove();
      finish(signal.reason);
    };
    function finish(error) {
      script.onload = script.onerror = null;
      signal.removeEventListener('abort', stop);
      if (error) reject(error);
      else resolve();
    }
    script.src = new URL(source, window.location.origin).href;
    script.onload = () => finish();
    script.onerror = () => finish(new Error(`无法加载比对所需的模型组件 ${source.split('/').pop()}。`));
    signal.addEventListener('abort', stop, { once: true });
    frameDocument.head.appendChild(script);
  });
}

export function canvasPng(canvas) {
  return new Promise((resolve, reject) => {
    canvas.toBlob(blob => {
      if (blob) resolve(blob);
      else reject(new Error('无法生成比对图片。'));
    }, 'image/png');
  });
}

export async function renderPhotoView(sceneDocument, calibrated, signal) {
  const frame = document.createElement('iframe');
  // 货架模板在脚本中缓存几何与材质，使用独立脚本执行环境隔离运行现场的缓存。
  frame.hidden = true;
  frame.title = '同视角渲染';
  document.body.appendChild(frame);
  let renderer;
  let session;
  try {
    for (const source of scripts) {
      signal.throwIfAborted();
      await appendScript(frame.contentDocument, source, signal);
    }
    signal.throwIfAborted();
    const globals = frame.contentWindow;
    const THREE = globals.THREE;
    const factories = globals.WcsEquipmentFactories.create({ THREE, globals });
    const loader = globals.WcsSceneDocumentLoader.create({ THREE, factories });
    const scene = new THREE.Scene();
    scene.add(new THREE.HemisphereLight(0xf5f8ff, 0x667388, 1.8));
    const key = new THREE.DirectionalLight(0xffffff, 1.4);
    key.position.set(-12, 22, 11);
    scene.add(key);
    session = loader.load(sceneDocument, { parent: scene });

    const near = 0.02;
    const bounds = new THREE.Box3().setFromObject(session.group);
    const probeCamera = makeProjectionCamera(THREE, calibrated, near, 100);
    const eye = new THREE.Vector3().setFromMatrixPosition(probeCamera.matrixWorld);
    const far = bounds.isEmpty() ? 100 : Math.max(100,
      bounds.getCenter(new THREE.Vector3()).distanceTo(eye) + bounds.getSize(new THREE.Vector3()).length());
    const camera = makeProjectionCamera(THREE, calibrated, near, far);
    renderer = new THREE.WebGLRenderer({ alpha: true, antialias: true, preserveDrawingBuffer: true });
    renderer.outputEncoding = THREE.sRGBEncoding;
    renderer.setClearColor(0x000000, 0);
    const [width, height] = imageSize(calibrated.width, calibrated.height,
      Math.min(renderer.capabilities.maxTextureSize, 1920));
    renderer.setSize(width, height, false);
    renderer.render(scene, camera);
    const blob = await canvasPng(renderer.domElement);
    signal.throwIfAborted();
    return { blob, warnings: session.summary.warnings };
  } finally {
    try {
      session?.dispose();
    } finally {
      try {
        renderer?.dispose();
        renderer?.forceContextLoss();
      } finally {
        frame.remove();
      }
    }
  }
}
