using System.Text.Json;
using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Modeling;

public sealed record LoadedTemplateScene(string TemplateCode, string Version, JsonObject Document);

/// <summary>
/// 从项目关联的模板包加载等价 SceneDocument（templates/{code}/scene.json），
/// 并按目标项目/场景重写 projectCode、sceneId 与对象 ID 前缀。
/// </summary>
public static class TemplateSceneLoader
{
    public static bool CanResolve(TemplateStore templates, string projectCode, string? templateCode) =>
        ResolvePath(templates, projectCode, templateCode) is not null;

    public static LoadedTemplateScene? TryLoad(TemplateStore templates, string projectCode, string? templateCode,
        string targetSceneId)
    {
        var resolved = ResolvePath(templates, projectCode, templateCode);
        if (resolved is null) return null;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(resolved.Value.Path)) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        if (root is null) return null;

        var normalizedProject = ProjectStore.NormalizeCode(projectCode);
        root["projectCode"] = normalizedProject;
        root["sceneId"] = targetSceneId;
        root["status"] = "draft";

        if (!string.Equals(normalizedProject, ProjectStore.DefaultCode, StringComparison.OrdinalIgnoreCase) &&
            root["objects"] is JsonArray objects)
        {
            foreach (var node in objects)
            {
                if (node is not JsonObject item) continue;
                var id = item["id"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(id) && id.StartsWith("default:", StringComparison.OrdinalIgnoreCase))
                    item["id"] = $"{normalizedProject}:{id["default:".Length..]}";
            }
        }

        var version = root["version"]?.GetValue<string>();
        return new LoadedTemplateScene(resolved.Value.Code, string.IsNullOrWhiteSpace(version) ? "1.0.0" : version!, root);
    }

    private static (string Code, string Path)? ResolvePath(TemplateStore templates, string projectCode, string? templateCode)
    {
        var direct = templates.ResolveSceneDocumentPath(templateCode);
        if (direct is not null)
        {
            var code = templates.Get(templateCode)?.Code ?? "asrs-standard";
            return (code, direct);
        }
        // 未声明模板但沿用平台默认内置 layout.js 的项目（如早期示例项目），等价场景仍对应 asrs-standard。
        if (string.IsNullOrWhiteSpace(templateCode))
        {
            var layoutPath = templates.ResolveSceneAssetPath(projectCode, templateCode, "layout.js");
            if (layoutPath is not null &&
                string.Equals(Path.GetFileName(layoutPath), "conveyor-layout.js", StringComparison.OrdinalIgnoreCase))
            {
                var builtin = templates.ResolveSceneDocumentPath("asrs-standard");
                if (builtin is not null) return ("asrs-standard", builtin);
            }
        }
        return null;
    }
}

/// <summary>
/// 首次升级/初始化时为默认项目播种模板等价场景（default/default -> 1.0.0 draft），
/// 让「版本与对象 / 绑定 / 项目问答 / AI 提案」开箱即可基于 159 个设备对象工作。
/// 通过 schema_migrations('009_default_template_scene') 保证只执行一次，不覆盖人工删改。
/// </summary>
public sealed class DefaultSceneSeedStep(TemplateStore templates, ILogger<DefaultSceneSeedStep> logger) : IPlatformSeedStep
{
    private const string MigrationId = "009_default_template_scene";

    public async Task SeedAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        await using (var checkMigration = new MySqlCommand(
            "SELECT 1 FROM schema_migrations WHERE id = @id LIMIT 1", connection))
        {
            checkMigration.Parameters.AddWithValue("@id", MigrationId);
            if (await checkMigration.ExecuteScalarAsync(cancellationToken) is not null) return;
        }

        long existingCount;
        await using (var checkScenes = new MySqlCommand(
            "SELECT COUNT(*) FROM model_scenes WHERE project_code = 'default' AND scene_id = 'default'", connection))
        {
            existingCount = Convert.ToInt64(await checkScenes.ExecuteScalarAsync(cancellationToken));
        }

        if (existingCount == 0)
        {
            var loaded = TemplateSceneLoader.TryLoad(templates, ProjectStore.DefaultCode, "asrs-standard", "default");
            if (loaded is not null)
            {
                loaded.Document["version"] = loaded.Version;
                var validated = SceneDocumentValidator.Validate(loaded.Document, ProjectStore.DefaultCode);
                if (validated.Report.Status != "fail")
                {
                    var docJson = loaded.Document.ToJsonString();
                    var hash = SceneVersionStore.Hash(docJson);
                    await using var insert = new MySqlCommand("""
                        INSERT IGNORE INTO model_scenes
                        (id, project_code, scene_id, version, parent_version, status, doc_json, doc_hash,
                         object_count, source_job_id, created_by, created_at, published_at)
                        VALUES (@id, 'default', 'default', @version, NULL, 'draft', @doc, @hash,
                                @objects, NULL, 'system', UTC_TIMESTAMP(6), NULL)
                        """, connection);
                    insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
                    insert.Parameters.AddWithValue("@version", loaded.Version);
                    insert.Parameters.AddWithValue("@doc", docJson);
                    insert.Parameters.AddWithValue("@hash", hash);
                    insert.Parameters.AddWithValue("@objects", validated.Report.Summary.Objects);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                    logger.LogInformation("Seeded default template scene ({Objects} objects)",
                        validated.Report.Summary.Objects);
                }
            }
        }

        await using var mark = new MySqlCommand(
            "INSERT IGNORE INTO schema_migrations (id, applied_at) VALUES (@id, UTC_TIMESTAMP(6))", connection);
        mark.Parameters.AddWithValue("@id", MigrationId);
        await mark.ExecuteNonQueryAsync(cancellationToken);
    }
}
