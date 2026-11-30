using System.Text.Json.Nodes;
using MySqlConnector;
using WcsGateway.Data;
using WcsGateway.Modeling;

internal static class SceneTransactionChecks
{
    internal static async Task RunAsync(PlatformDatabase database, string root)
    {
        const string project = "default";
        const string baseline = "draft-1";
        var scenes = new SceneVersionStore(database);
        var proposals = new AiProposalStore(database);
        var fixture = await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "modeling", "scene-valid.json"));

        async Task<string> SeedAsync(string name)
        {
            var id = "p1-" + name + "-" + Guid.NewGuid().ToString("N")[..8];
            var document = JsonNode.Parse(fixture)!.AsObject();
            document["sceneId"] = id;
            await scenes.ImportAsync(project, id, document.ToJsonString(), baseline, null, null, 4, "test");
            return id;
        }

        static JsonObject Change(string key, double height) => new()
        {
            ["schemaVersion"] = 1,
            ["projectCode"] = project,
            ["changeSetId"] = key,
            ["idempotencyKey"] = key,
            ["baseVersion"] = baseline,
            ["author"] = "test",
            ["changes"] = new JsonArray(new JsonObject
            {
                ["objectId"] = "default:1:rack:RA01",
                ["field"] = "size.height",
                ["before"] = 10,
                ["after"] = height,
                ["allowedRange"] = new JsonArray(4, 20)
            })
        };
        Task<ManualSceneChangeResult> Apply(string scene, string key, double height = 11) =>
            scenes.CommitManualChangeAsync(project, scene, baseline, Change(key, height), key, key, "test");
        Task<AiProposalRecord> Propose(string scene) => proposals.CreateAsync(project, scene, baseline,
            new AiProposalDraft(Change("p1-proposal", 11), "test", "heuristic", "offline"), "test");

        var same = await SeedAsync("same");
        var replays = await Task.WhenAll(Apply(same, "p1-same-key"), Apply(same, "p1-same-key"));
        Assert(replays.Count(r => r.Status == SceneMutationStatus.Created) == 1 &&
            replays.Count(r => r.Status == SceneMutationStatus.Replayed) == 1,
            "Concurrent same-key changes create one draft and replay once");
        Assert((await scenes.ListAsync(project, same)).Count == 2, "Expected one new draft");
        Assert((await Apply(same, "p1-same-key", 12)).Status == SceneMutationStatus.Conflict,
            "Reuse of a new key with different changes must conflict");

        var legacy = await SeedAsync("legacy");
        await using (var connection = await database.OpenAsync())
        {
            // 模拟旧版写入的记录，其中 report_json 没有请求指纹。
            await using var command = new MySqlCommand("""
                INSERT INTO model_changesets
                    (id, project_code, scene_id, idempotency_key, change_set_id, base_version,
                     result_version, status, report_json, created_by, created_at)
                VALUES (UUID(), 'default', @scene, 'legacy-saved-key', 'legacy-saved-id', 'draft-1',
                    'draft-1', 'applied', '{"kind":"fixture"}', 'test', UTC_TIMESTAMP(6))
                """, connection);
            command.Parameters.AddWithValue("@scene", legacy);
            await command.ExecuteNonQueryAsync();
        }
        Assert((await Apply(legacy, "legacy-saved-key")).Status == SceneMutationStatus.Replayed,
            "Existing successful rows without a request hash must replay");

        var rejected = await SeedAsync("invalid");
        for (var attempt = 0; attempt < 2; attempt++)
            Assert((await Apply(rejected, "p1-invalid-key", 30)).Status == SceneMutationStatus.Rejected,
                "Invalid change must return its validation report on retry");
        Assert((await scenes.ListAsync(project, rejected)).Count == 1, "Invalid change must not write a draft");

        var fork = await SeedAsync("fork");
        var forks = await Task.WhenAll(Apply(fork, "p1-fork-key1"), Apply(fork, "p1-fork-key2", 12));
        Assert(forks.Count(r => r.Status == SceneMutationStatus.Created) == 1 &&
            forks.Count(r => r.Status == SceneMutationStatus.Conflict) == 1,
            "Two different changes cannot both succeed on the same head");

        var ai = await SeedAsync("ai");
        var proposal = await Propose(ai);
        var approvals = await Task.WhenAll(
            scenes.ApproveSceneProposalAsync(project, proposal.Id, null, "test"),
            scenes.ApproveSceneProposalAsync(project, proposal.Id, null, "test"));
        var approved = approvals.Single(r => r.Status == SceneMutationStatus.Created);
        Assert(approvals.Count(r => r.Status == SceneMutationStatus.Conflict) == 1 &&
            approved.Proposal?.ResultVersion == approved.Info?.Version &&
            (await scenes.ListAsync(project, ai)).Count == 2, "Concurrent approvals must create exactly one matching draft");

        var race = await SeedAsync("ai-race");
        proposal = await Propose(race);
        var approve = scenes.ApproveSceneProposalAsync(project, proposal.Id, null, "test");
        var reject = proposals.DecideAsync(project, proposal.Id, "rejected", "test", null, null);
        await Task.WhenAll(approve, reject);
        var persisted = await proposals.GetAsync(project, proposal.Id);
        var versions = await scenes.ListAsync(project, race);
        Assert(persisted is not null &&
            (persisted.Status == "approved" && !reject.Result && versions.Count == 2 ||
             persisted.Status == "rejected" && reject.Result && versions.Count == 1),
            "Approve/reject race must leave a consistent proposal and version history");

        var rollback = await SeedAsync("rollback");
        async Task Execute(string statement)
        {
            await using var connection = await database.OpenAsync();
            await using var command = new MySqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();
        }
        await Execute("""
            CREATE TRIGGER wcs_p1_fail_changeset BEFORE INSERT ON model_changesets FOR EACH ROW
            BEGIN
                IF NEW.idempotency_key = 'p1-rollback-key' THEN
                    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'intentional P1 test failure';
                END IF;
            END
            """);
        try
        {
            try
            {
                await Apply(rollback, "p1-rollback-key");
                throw new InvalidOperationException("Expected idempotency write failure");
            }
            catch (MySqlException ex) when (ex.Number == 1644) { }
            Assert((await scenes.ListAsync(project, rollback)).Count == 1 &&
                await scenes.FindChangesetAsync(project, rollback, "p1-rollback-key") is null,
                "Idempotency write failure must roll back the draft");
        }
        finally { await Execute("DROP TRIGGER IF EXISTS wcs_p1_fail_changeset"); }
        Assert((await Apply(rollback, "p1-rollback-key")).Status == SceneMutationStatus.Created,
            "A fully rolled-back request must be retryable");
        Console.WriteLine("PASS: scene replay, legacy rows, competing drafts, AI approval races and rollback.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
