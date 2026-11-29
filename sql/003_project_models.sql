-- 003: 项目建模结构(楼层 + 库区),行 id 即项目编码,与看板配置同约定。
-- 网关启动时也会自动执行等价建表语句(PlatformDatabase.SchemaStatements),
-- 本文件用于手工初始化/审计留档。
CREATE TABLE IF NOT EXISTS project_models (
  code VARCHAR(32) NOT NULL PRIMARY KEY,
  model_json LONGTEXT NOT NULL,
  updated_by VARCHAR(32) NOT NULL,
  updated_at DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

-- 默认项目承接现有现场结构:两层单库区,与内置布局一致。
INSERT IGNORE INTO project_models (code, model_json, updated_by, updated_at)
VALUES ('default',
 '{"floors":[{"level":1,"name":"一层"},{"level":2,"name":"二层"}],"zones":[{"key":"main","name":"主库区","floors":[1,2],"description":"5 巷道 · 共用 TC01–TC05"}]}',
 'system', UTC_TIMESTAMP(6));

INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('003_project_models', UTC_TIMESTAMP(6));
