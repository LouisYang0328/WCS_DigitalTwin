using MySqlConnector;
using WcsGateway.Data;
using WcsGateway.Modeling;

internal static class ProjectBindingChecks
{
    public static async Task RunAsync(PlatformDatabase database, string root,
        CancellationToken cancellationToken = default)
    {
        var code = "store-" + Guid.NewGuid().ToString("N")[..12];
        await CheckProjectRollbackAsync(database, root, code, cancellationToken);
        await CheckConcurrentBindingsAsync(database, code, cancellationToken);
        Console.WriteLine("PASS: Project registration rolls back all writes; concurrent bindings preserve object ownership and revisions.");
    }

    private static async Task CheckProjectRollbackAsync(PlatformDatabase database, string root, string code,
        CancellationToken cancellationToken)
    {
        var templates = new TemplateStore(root);
        var template = templates.Get("asrs-standard")
            ?? throw new InvalidOperationException("The standard template is required for project rollback checks.");
        Require(template.Model is not null, "The standard template must write a model during project creation.");
        var projects = new ProjectStore(database, templates);
        var request = new ProjectCreateRequest(code, "Store rollback check", null, template.Code, null, null);

        // The preexisting model forces a failure after the project, audit and dashboard writes.
        await ChangeFixtureAsync("""
            INSERT INTO project_models (code, model_json, updated_by, updated_at)
            VALUES (@code, '{}', 'store-check', UTC_TIMESTAMP(6))
            """);
        try
        {
            await projects.CreateAsync(request, "store-check", cancellationToken);
            throw new InvalidOperationException("A late-stage duplicate model did not fail project creation.");
        }
        catch (MySqlException error) when (error.Number == 1062)
        {
            Require(await ReadCountsAsync() == (0, 0, 1, 0),
                "Failed creation must leave only the preexisting test model.");
        }
        finally
        {
            await ChangeFixtureAsync("DELETE FROM project_models WHERE code = @code");
        }

        var created = await projects.CreateAsync(request, "store-check", cancellationToken);
        Require(created.Code == code && await ReadCountsAsync() == (1, 1, 1, 2),
            "A retry must create one project, dashboard and model, with both audit entries.");

        async Task ChangeFixtureAsync(string sql)
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@code", code);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        async Task<(long Projects, long Dashboards, long Models, long Audits)> ReadCountsAsync()
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand("""
                SELECT (SELECT COUNT(*) FROM projects WHERE code = @code),
                       (SELECT COUNT(*) FROM dashboard_configs WHERE id = @code),
                       (SELECT COUNT(*) FROM project_models WHERE code = @code),
                       (SELECT COUNT(*) FROM audit_logs WHERE target = @code)
                """, connection);
            command.Parameters.AddWithValue("@code", code);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            Require(await reader.ReadAsync(cancellationToken), "Project counts could not be read.");
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
    }

    private static async Task CheckConcurrentBindingsAsync(PlatformDatabase database, string project,
        CancellationToken cancellationToken)
    {
        var bindings = new BindingStore(database);
        const string scene = "ownership";
        const string sharedCode = "shared-device";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenders = Enumerable.Range(1, 4).Select(index => ClaimAsync($"object-{index}")).ToArray();
        start.SetResult();
        var outcomes = await Task.WhenAll(contenders);
        var winner = outcomes.OfType<ObjectBinding>().Single();
        var rows = await bindings.ListAsync(project, scene, cancellationToken);
        Require(rows.Count == 1 && rows[0] == winner && winner.Revision == 1 && winner.Notes == winner.ObjectId,
            "Different objects competing for one business code must not change the winning row.");

        var other = await SaveAsync(scene, "existing-object", "other-device", "original");
        Require(await ClaimAsync(other.ObjectId) is null, "An existing binding must also reject a business code owned by another object.");
        Require(await bindings.GetAsync(project, scene, other.ObjectId, cancellationToken) == other &&
            await bindings.GetAsync(project, scene, winner.ObjectId, cancellationToken) == winner,
            "A rejected update must leave both existing bindings unchanged.");

        const string ownScene = "same-object";
        var startSameObject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new[] { "first-note", "second-note" }.Select(async note =>
        {
            await startSameObject.Task.WaitAsync(cancellationToken);
            return await SaveAsync(ownScene, "single-object", sharedCode, note);
        }).ToArray();
        startSameObject.SetResult();
        var revisions = (await Task.WhenAll(updates)).OrderBy(binding => binding.Revision).ToArray();
        Require(revisions[0].Revision == 1 && revisions[1].Revision == 2 && revisions[0].Id == revisions[1].Id &&
            await bindings.GetAsync(project, ownScene, "single-object", cancellationToken) == revisions[1],
            "Concurrent writes to one object must keep its ID and increment the saved revision.");

        Task<ObjectBinding> SaveAsync(string targetScene, string objectId, string code, string notes) =>
            bindings.UpsertAsync(project, targetScene, objectId,
                new BindingRequest(code, null, "none", null, null, "draft", notes),
                "store-check", cancellationToken);

        async Task<ObjectBinding?> ClaimAsync(string objectId)
        {
            await start.Task.WaitAsync(cancellationToken);
            try
            {
                return await SaveAsync(scene, objectId, sharedCode, objectId);
            }
            catch (ArgumentException error) when (error.Message.StartsWith($"业务编号 {sharedCode} 已绑定到对象", StringComparison.Ordinal))
            {
                return null;
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
