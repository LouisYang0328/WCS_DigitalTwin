-- 005: 场景版本与变更集(P2-09)。
-- 版本不可变:同一 (project, scene, version) 只能存在一行;发布只移动指针,
-- 旧版本保留为 archived,便于回退与审计;变更集按幂等键唯一,重复提交不会产生两个草稿。
-- 网关启动时也会自动执行等价建表语句(PlatformDatabase.SchemaStatements),
-- 本文件用于手工初始化/审计留档。
CREATE TABLE IF NOT EXISTS model_scenes (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  version VARCHAR(64) NOT NULL,
  parent_version VARCHAR(64) NULL,
  status VARCHAR(16) NOT NULL,
  doc_json LONGTEXT NOT NULL,
  doc_hash CHAR(64) NOT NULL,
  object_count INT NOT NULL DEFAULT 0,
  source_job_id CHAR(36) NULL,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  published_at DATETIME(6) NULL,
  UNIQUE KEY uk_model_scenes_version (project_code, scene_id, version),
  INDEX ix_model_scenes_head (project_code, scene_id, created_at),
  INDEX ix_model_scenes_status (project_code, scene_id, status)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS model_changesets (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  idempotency_key VARCHAR(128) NOT NULL,
  change_set_id VARCHAR(64) NOT NULL,
  base_version VARCHAR(64) NOT NULL,
  result_version VARCHAR(64) NULL,
  status VARCHAR(16) NOT NULL,
  report_json LONGTEXT NULL,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  UNIQUE KEY uk_model_changesets_key (project_code, scene_id, idempotency_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('005_scene_versions', UTC_TIMESTAMP(6));
