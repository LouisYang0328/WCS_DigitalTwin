-- 007: 照片标定(P4)与 AI 提案(P5)。
-- 标定结果独立存储并按场景版本归档；AI 提案只进入待审批状态，
-- 审批通过后才走与人工变更集相同的"校验→新版本"路径。
CREATE TABLE IF NOT EXISTS photo_calibrations (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  scene_version VARCHAR(64) NOT NULL,
  photo_asset_id CHAR(36) NULL,
  status VARCHAR(16) NOT NULL,
  evidence_level VARCHAR(4) NOT NULL,
  calibration_json LONGTEXT NOT NULL,
  median_px DOUBLE NULL,
  p95_px DOUBLE NULL,
  world_median_mm DOUBLE NULL,
  sample_count INT NOT NULL DEFAULT 0,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  INDEX ix_photo_calibrations_scene (project_code, scene_id, scene_version)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

CREATE TABLE IF NOT EXISTS ai_proposals (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  base_version VARCHAR(64) NOT NULL,
  status VARCHAR(16) NOT NULL,
  provider VARCHAR(32) NOT NULL,
  model VARCHAR(64) NOT NULL DEFAULT '',
  changeset_json LONGTEXT NOT NULL,
  rationale LONGTEXT NULL,
  created_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  decided_by VARCHAR(32) NULL,
  decided_at DATETIME(6) NULL,
  result_version VARCHAR(64) NULL,
  error_json LONGTEXT NULL,
  INDEX ix_ai_proposals_scene (project_code, scene_id, status)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('007_photo_ai', UTC_TIMESTAMP(6));
