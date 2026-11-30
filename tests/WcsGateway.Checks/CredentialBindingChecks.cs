using Microsoft.Extensions.Logging.Abstractions;
using WcsGateway.Data;
using WcsGateway.Modeling;

internal static class CredentialBindingChecks
{
    public static async Task RunAsync()
    {
        var mysql = IntegrationRequestValidator.Validate(new IntegrationRequest
        {
            Name = "Warehouse", Type = "mysql", Host = "db.example.invalid",
            Database = "warehouse", Username = "wcs", Password = "test-stored-password"
        }, "it-check");
        var sameTarget = new IntegrationRequest
        {
            Name = "New label", Type = "MySQL", Host = "DB.example.invalid",
            Database = "another-schema", Username = "wcs"
        };
        Check(IntegrationRequestValidator.ValidateUpdate(sameTarget, mysql).Password == mysql.Password,
            "Same database server and account keep the stored password");
        Check(IntegrationRequestValidator.ValidateCatalog(sameTarget, mysql).Password == mysql.Password,
            "Catalog lookups on the same destination keep the stored password");

        sameTarget.Host = "replacement.example.invalid";
        await RejectAsync(() => Task.FromResult(IntegrationRequestValidator.ValidateUpdate(sameTarget, mysql)),
            "Changing server on save requires an explicit password");
        await RejectAsync(() => Task.FromResult(IntegrationRequestValidator.ValidateCatalog(sameTarget, mysql)),
            "Changing server for a catalog lookup requires an explicit password");
        sameTarget.Host = mysql.Host;
        sameTarget.Username = "another-account";
        await RejectAsync(() => Task.FromResult(IntegrationRequestValidator.ValidateCatalog(sameTarget, mysql)),
            "Changing username on the same database server requires an explicit password");
        sameTarget.Password = "test-new-password";
        Check(IntegrationRequestValidator.ValidateUpdate(sameTarget, mysql).Password == sameTarget.Password,
            "An explicit replacement for the new destination is accepted");

        var oracle = mysql with { Type = "oracle", Port = 1521, Database = "warehouse" };
        var otherOracleService = new IntegrationRequest
        {
            Type = "oracle", Host = oracle.Host, Username = oracle.Username, Database = "other"
        };
        await RejectAsync(() => Task.FromResult(IntegrationRequestValidator.ValidateCatalog(otherOracleService, oracle)),
            "Changing Oracle service name requires an explicit password");

        var directory = Path.Combine(Path.GetTempPath(), $"wcs-credential-check-{Guid.NewGuid():N}");
        var projectDirectory = Path.Combine(directory, "default");
        var projectFile = Path.Combine(projectDirectory, "ai-config.json");
        try
        {
            const string firstEndpoint = "https://first.example.invalid/v1/chat/completions";
            const string secondEndpoint = "https://second.example.invalid/v1/chat/completions";
            var global = new AiOptions { Enabled = true, Endpoint = firstEndpoint, ApiKey = "test-global-key" };
            var store = new AiProjectConfigStore(directory, global);
            var factory = new AiProviderFactory(global, store, new OfflineFactory(), NullLoggerFactory.Instance);

            Check(AiProjectConfigStore.Merge(global, new AiProjectConfigRecord
            {
                Endpoint = "https://FIRST.example.invalid:443/v1/chat/completions"
            }).ApiKey == global.ApiKey, "Equivalent AI URLs can use the global key");
            Check(!AiProjectConfigStore.Merge(global, new AiProjectConfigRecord
            {
                Endpoint = firstEndpoint + "?environment=other"
            }).HasKey, "Previously saved endpoint overrides cannot use a global key bound to another URL");
            Check(AiProjectConfigStore.Merge(global, new AiProjectConfigRecord
            {
                Endpoint = secondEndpoint, ApiKey = "test-legacy-project-key"
            }).ApiKey == "test-legacy-project-key", "Legacy config with both URL and project key is compatible");
            await RejectAsync(() => factory.ResolveDraftAsync("default",
                new AiProjectConfigRequest { Endpoint = secondEndpoint }),
                "A draft probe cannot carry the global key to a changed endpoint");
            await RejectAsync(() => store.SaveAsync("default", new AiProjectConfigRequest { Endpoint = secondEndpoint }),
                "Saving a changed endpoint cannot carry the global key");
            Check(!File.Exists(projectFile), "Rejected requests do not create config files");

            var saved = await store.SaveAsync("default", new AiProjectConfigRequest { ApiKey = "test-project-key" });
            Check(saved.ApiKeyEndpoint == firstEndpoint, "A project key is bound even with an implicit global URL");
            var migratedGlobal = global.Clone();
            migratedGlobal.Endpoint = secondEndpoint;
            var persisted = await new AiProjectConfigStore(directory, migratedGlobal).GetAsync("default");
            Check(!AiProjectConfigStore.Merge(migratedGlobal, persisted).HasKey,
                "Persisted project key does not follow later global URL changes or fall back to a different key");
            await RejectAsync(() => factory.ResolveDraftAsync("default",
                new AiProjectConfigRequest { Endpoint = secondEndpoint }),
                "A draft probe cannot carry a project key to a changed endpoint");
            var draft = await factory.ResolveDraftAsync("default",
                new AiProjectConfigRequest { Endpoint = secondEndpoint, ApiKey = "test-draft-key" });
            Check(draft.Options.ApiKey == "test-draft-key", "The explicitly supplied draft key is used");
            Check((await store.GetAsync("default"))?.ApiKey == saved.ApiKey, "Draft overrides do not persist");

            var cleared = await store.SaveAsync("default",
                new AiProjectConfigRequest { Endpoint = secondEndpoint, ClearApiKey = true });
            Check(cleared.ApiKey == "" && !AiProjectConfigStore.Merge(global, cleared).HasKey,
                "Explicit clear can change the URL and prevents global fallback");
        }
        finally
        {
            if (File.Exists(projectFile)) File.Delete(projectFile);
            if (Directory.Exists(projectDirectory)) Directory.Delete(projectDirectory);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }

        Console.WriteLine("PASS: Integration passwords and AI API keys are inherited only for the same destination.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task RejectAsync(Func<Task> run, string message)
    {
        try { await run(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(message);
    }

    private sealed class OfflineFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("Credential binding checks must not open a network connection.");
    }
}
