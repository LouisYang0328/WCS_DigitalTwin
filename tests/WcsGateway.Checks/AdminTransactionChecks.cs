using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using WcsGateway.Data;
using WcsGateway.Security;

internal static class AdminTransactionChecks
{
    internal static async Task<PlatformDatabase> RunAsync(MySqlOptions options)
    {
        var runtime = new PlatformOptions { Mode = PlatformModes.Runtime };
        var withoutPassword = new SecurityOptions();
        var unconfigured = new PlatformDatabase(options, withoutPassword,
            NullLogger<PlatformDatabase>.Instance, platform: runtime);
        await ExpectRejected(() => unconfigured.InitializeAsync(default), "Runtime 数据库");
        Assert(!unconfigured.IsReady, "Fresh Runtime must require an explicit bootstrap password");

        var security = new SecurityOptions
        {
            BootstrapAdminPassword = "test-" + Guid.NewGuid().ToString("N")
        };
        var configured = new PlatformDatabase(options, security,
            NullLogger<PlatformDatabase>.Instance, platform: runtime);
        await configured.InitializeAsync(default);
        // 重启不应重新播种、重置密码或要求保留引导配置。
        await unconfigured.InitializeAsync(default);
        var auth = new AuthService(unconfigured, withoutPassword);
        var builtIn = await auth.LoginAsync("sa", security.BootstrapAdminPassword);
        Assert(builtIn is not null, "Existing credentials survive Runtime startup without bootstrap configuration");
        var builtInId = builtIn!.User.Id;

        var other = await auth.CreateUserAsync(new("p1-review-admin", "P1 test admin",
            security.BootstrapAdminPassword, PlatformRoles.SuperAdmin), "test");
        for (var round = 0; round < 4; round++)
        {
            var contender = round % 2 == 1;
            // 使用独立服务对象，验证保护来自数据库锁，而非单进程内的锁。
            var peer = new AuthService(configured, security);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> TryChange(Func<Task<bool>> change)
            {
                await start.Task;
                try { return await change(); }
                catch (ArgumentException ex) when (ex.Message.Contains("至少需要保留一个", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            var disable = TryChange(() => auth.SetUserEnabledAsync(builtInId, false, "test"));
            var competing = TryChange(() => contender
                ? peer.DeleteUserAsync(other.Id, "test")
                : peer.SetUserEnabledAsync(other.Id, false, "test"));
            start.SetResult();
            var results = await Task.WhenAll(disable, competing);
            var users = await auth.ListUsersAsync();
            Assert(results.Count(result => result) == 1 &&
                users.Count(user => user.Enabled && user.Role == PlatformRoles.SuperAdmin) == 1,
                "Concurrent admin changes must leave exactly one active admin");

            await auth.SetUserEnabledAsync(builtInId, true, "test");
            if (users.Any(user => user.Id == other.Id))
                await auth.SetUserEnabledAsync(other.Id, true, "test");
            else
                other = await auth.CreateUserAsync(new(other.Username, other.DisplayName,
                    security.BootstrapAdminPassword, PlatformRoles.SuperAdmin), "test");
        }

        // 审计写入失败时，账户与现有会话保持原状。
        var login = await auth.LoginAsync(other.Username, security.BootstrapAdminPassword);
        Assert(login is not null, "Test admin should log in");
        await using (var connection = await unconfigured.OpenAsync())
        {
            await using var trigger = new MySqlCommand("""
                CREATE TRIGGER wcs_p1_fail_user_audit BEFORE INSERT ON audit_logs FOR EACH ROW
                BEGIN
                    IF NEW.actor = 'p1-fail-audit' THEN
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'intentional P1 test failure';
                    END IF;
                END
                """, connection);
            await trigger.ExecuteNonQueryAsync();
        }
        try
        {
            try
            {
                await auth.SetUserEnabledAsync(other.Id, false, "p1-fail-audit");
                throw new InvalidOperationException("Expected audit failure");
            }
            catch (MySqlException ex) when (ex.Number == 1644) { }
            Assert(await auth.FindByTokenAsync(login!.Token) is not null, "Rollback must preserve the active session");
        }
        finally
        {
            await using var connection = await unconfigured.OpenAsync();
            await using var trigger = new MySqlCommand("DROP TRIGGER IF EXISTS wcs_p1_fail_user_audit", connection);
            await trigger.ExecuteNonQueryAsync();
        }

        await auth.DeleteUserAsync(other.Id, "test");
        Console.WriteLine("PASS: Runtime bootstrap, legacy account compatibility, concurrent admin changes and audit rollback.");
        return unconfigured;
    }

    private static async Task ExpectRejected(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected rejected Runtime bootstrap");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
