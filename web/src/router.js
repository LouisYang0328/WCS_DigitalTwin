import { createRouter, createWebHistory } from 'vue-router';
import { auth, can } from './store/auth';

// 三维现场不是路由组件：它在 App.vue 里常驻（v-show 切显隐），引擎与 WebGL 上下文不随路由销毁。
// devices/simulator 才是路由视图，懒加载，只有工程师/超管能进（服务端同时把关页面与 API）。
// 项目化后路由带 /p/:code 前缀；旧的 /devices、/simulator 重定向到默认项目,保持兼容。
const routes = [
  { path: '/', name: 'twin', component: { render: () => null }, meta: { twin: true } },
  { path: '/p/:code', name: 'project-twin', component: { render: () => null }, meta: { twin: true } },
  { path: '/devices', redirect: '/p/default/devices' },
  { path: '/simulator', redirect: '/p/default/simulator' },
  { path: '/integrations', redirect: '/p/default/integrations' },
  { path: '/admin', redirect: '/p/default/admin' },
  { path: '/modeling', redirect: '/p/default/modeling' },
  {
    path: '/p/:code/admin',
    name: 'project-admin',
    component: () => import('./views/ProjectAdminView.vue'),
    meta: { requiresProjectAdmin: true }
  },
  {
    // CAD 建模工作台:导入→校验→绑定→发布/回退。写接口在服务端另有 Workbench + model:* 门禁。
    path: '/p/:code/modeling',
    name: 'modeling',
    component: () => import('./views/ModelingView.vue'),
    meta: { requiresModeling: true }
  },
  {
    path: '/p/:code/devices',
    name: 'devices',
    component: () => import('./views/DevicesView.vue'),
    meta: { requiresConnections: true }
  },
  {
    path: '/p/:code/integrations',
    name: 'integrations',
    component: () => import('./views/IntegrationsView.vue'),
    meta: { requiresIntegrations: true }
  },
  {
    path: '/p/:code/simulator',
    name: 'simulator',
    component: () => import('./views/SimulatorView.vue'),
    meta: { requiresConnections: true }
  },
  {
    // 项目定制页面:组件按 web/src/projects/{code}/pages/{pageKey}.vue 约定解析,
    // 页面清单由服务端 capabilities 下发,这里只做登录后的统一宿主。
    path: '/p/:code/x/:pageKey',
    name: 'custom-page',
    component: () => import('./views/CustomPageHost.vue')
  },
  { path: '/:pathMatch(.*)*', redirect: '/' }
];

export const router = createRouter({
  history: createWebHistory(),
  routes
});

router.beforeEach(to => {
  if (to.meta.requiresConnections && auth.status === 'authenticated' && !can('manage:connections')) {
    return { path: '/' };
  }
  if (to.meta.requiresIntegrations && auth.status === 'authenticated' && !can('manage:integrations')) {
    return { path: '/' };
  }
  if (to.meta.requiresProjectAdmin && auth.status === 'authenticated' && !can('manage:projects')) {
    return { path: '/' };
  }
  if (to.meta.requiresModeling && auth.status === 'authenticated' && !can('model:import')) {
    return { path: '/' };
  }
  return true;
});
