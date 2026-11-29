-- 004: 建模资产与作业(P1-05)。
-- 资产只存元数据,原件落 data/projects/{code}/modeling/(已 gitignore,不经静态路径暴露);
-- 作业表带 attempt/租约/心跳字段,保证"迟到结果不能覆盖有效结果"。
-- 网关启动时也会自动执行等价建表语句(PlatformDatabase.SchemaStatements),
-- 本文件用于手工初始化/审计留档。
CREATE TABLE IF NOT EXISTS model_assets (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  kind VARCHAR(16) NOT NULL,
  display_name VARCHAR(120) NOT NULL,
  file_name VARCHAR(120) NOT NULL,
  size_bytes BIGINT NOT NULL,
  sha256 CHAR(64) NOT NULL,
  content_type VARCHAR(80) NOT NULL DEFAULT '',
  storage_path VARCHAR(300) NOT NULL,
  uploaded_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  INDEX ix_model_assets_project (project_code, created_at),
  INDEX ix_model_assets_hash (project_code, sha256)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS model_jobs (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  asset_id CHAR(36) NULL,
  kind VARCHAR(24) NOT NULL,
  status VARCHAR(24) NOT NULL,
  attempt INT NOT NULL DEFAULT 0,
  progress INT NOT NULL DEFAULT 0,
  stage VARCHAR(40) NOT NULL DEFAULT '',
  cancel_requested TINYINT(1) NOT NULL DEFAULT 0,
  lease_until DATETIME(6) NULL,
  worker VARCHAR(64) NULL,
  input_json LONGTEXT NULL,
  output_json LONGTEXT NULL,
  error_json LONGTEXT NULL,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  updated_at DATETIME(6) NOT NULL,
  INDEX ix_model_jobs_project_status (project_code, status, created_at),
  INDEX ix_model_jobs_lease (status, lease_until)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('004_modeling', UTC_TIMESTAMP(6));
