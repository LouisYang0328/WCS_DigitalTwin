-- 006: 场景对象与业务/网关设备的显式绑定(P3-04)。
-- 一个对象一条绑定;业务编号在同一场景内唯一,避免两个对象指向同一台设备;
-- revision 随更新递增,用于绑定快照与审计比对。
CREATE TABLE IF NOT EXISTS model_bindings (
  id CHAR(36) NOT NULL PRIMARY KEY,
  project_code VARCHAR(32) NOT NULL,
  scene_id VARCHAR(64) NOT NULL,
  object_id VARCHAR(80) NOT NULL,
  business_code VARCHAR(40) NOT NULL,
  gateway_id VARCHAR(64) NULL,
  protocol VARCHAR(16) NOT NULL DEFAULT 'none',
  source_drawing_no VARCHAR(32) NULL,
  calibration_id VARCHAR(64) NULL,
  status VARCHAR(16) NOT NULL DEFAULT 'draft',
  notes VARCHAR(200) NOT NULL DEFAULT '',
  revision INT NOT NULL DEFAULT 1,
  updated_by VARCHAR(32) NOT NULL,
  created_at DATETIME(6) NOT NULL,
  updated_at DATETIME(6) NOT NULL,
  UNIQUE KEY uk_model_bindings_object (project_code, scene_id, object_id),
  UNIQUE KEY uk_model_bindings_business (project_code, scene_id, business_code),
  INDEX ix_model_bindings_project (project_code, scene_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES ('006_model_bindings', UTC_TIMESTAMP(6));
