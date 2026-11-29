import { defineConfig, loadEnv } from 'vite';
import vue from '@vitejs/plugin-vue';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const workspaceRoot = path.resolve(here, '..');
const assetRoot = path.join(workspaceRoot, 'assets');

/* 三维引擎、样式与模型仍放在仓库根目录的 assets/ 下：网关按 /assets 原样托管，
 * 这里只负责在 dev 时把 /assets/* 映射到工作区，免得起网关才能调试界面。 */
function workspaceAssets() {
  const types = {
    '.js': 'text/javascript; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.png': 'image/png',
    '.jpg': 'image/jpeg',
    '.svg': 'image/svg+xml'
  };
  return {
    name: 'wcs-workspace-assets',
    configureServer(server) {
      server.middlewares.use('/assets', (req, res, next) => {
        let rel;
        try {
          rel = decodeURIComponent((req.url || '').split('?')[0]).replace(/^\/+/, '');
        } catch (error) {
          if (error instanceof URIError) return next();
          throw error;
        }
        const file = path.resolve(assetRoot, rel);
        const relativePath = path.relative(assetRoot, file);
        if (relativePath === '..' || relativePath.startsWith('..' + path.sep) || path.isAbsolute(relativePath)) return next();
        // 项目级覆盖由网关工作目录生成，前端工作树不持有这份运行数据。
        if (relativePath.startsWith('projects' + path.sep)) return next();
        if (!fs.existsSync(file) || !fs.statSync(file).isFile()) return next();
        res.setHeader('Content-Type', types[path.extname(file)] || 'application/octet-stream');
        res.setHeader('Cache-Control', 'no-cache');
        fs.createReadStream(file).pipe(res);
      });
    }
  };
}

export default defineConfig(({ mode }) => {
  const { WCS_GATEWAY_URL: gatewayUrl = 'http://127.0.0.1:5081' } = loadEnv(mode, here, 'WCS_');
  return {
    plugins: [vue(), workspaceAssets()],
    // app/ 是构建目录，网关将它作为站点根托管。
    base: './',
    server: {
      host: '127.0.0.1',
      port: 5173,
      strictPort: true,
      proxy: {
        '/api': gatewayUrl,
        '/templates': gatewayUrl,
        '/assets/projects': gatewayUrl
      }
    },
    build: {
      outDir: path.resolve(workspaceRoot, 'app'),
      emptyOutDir: true,
      assetsDir: 'bundle',
      target: 'es2020',
      sourcemap: false
    }
  };
});
