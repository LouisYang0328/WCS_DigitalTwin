-- Project-scoped photo workbench configuration and client-rendered evidence metadata.
CREATE TABLE IF NOT EXISTS project_photo_configs (
  project_code VARCHAR(32) NOT NULL PRIMARY KEY,
  config_json LONGTEXT NOT NULL,
  updated_by VARCHAR(32) NOT NULL,
  updated_at DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS photo_evidence (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  calibration_id CHAR(36) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  scene_version VARCHAR(64) NOT NULL,
  asset_id CHAR(36) NOT NULL,
  mode VARCHAR(16) NOT NULL,
  opacity DOUBLE NOT NULL,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  INDEX ix_photo_evidence_calibration (project_code, calibration_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('008_photo_workbench', UTC_TIMESTAMP(6));
