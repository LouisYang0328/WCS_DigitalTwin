using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using WcsGateway.Data;

namespace WcsGateway.Security;

public sealed partial class AuthService(PlatformDatabase database, SecurityOptions security)
{
    private const int MaxPasswordLength = 128;
    private static readonly TimeSpan SessionLifetimeGuard = TimeSpan.FromDays(30);
    private static readonly TimeSpan SessionActivityWriteInterval = TimeSpan.FromMinutes(1);

    public async Task<SessionLogin?> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        username = username?.Trim() ?? "";
        // 启动配置中的内置管理员密码此前没有长度限制。
        var maxLength = Math.Max(MaxPasswordLength, security.BootstrapAdminPassword?.Length ?? 0);
        if (username.Length is < 2 or > 32 || string.IsNullOrEmpty(password) || password.Length > maxLength) return null;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT u.id, u.username, u.display_name, u.password_hash, u.role, u.enabled, r.permissions
            FROM users u JOIN roles r ON r.id = u.role
            WHERE u.username = @username LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@username", username);
        string id, displayName, passwordHash, role;
        bool enabled;
        IReadOnlyList<string> permissions;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            id = reader.GetGuid("id").ToString("D");
            displayName = reader.GetString("display_name");
            passwordHash = reader.GetString("password_hash");
            role = reader.GetString("role");
            enabled = reader.GetBoolean("enabled");
            permissions = ParsePermissions(reader.GetString("permissions"), role);
        }
        if (!enabled || !PasswordHasher.Verify(password, passwordHash)) return null;

        var now = DateTime.UtcNow;
        // 清理全局会话时不持有用户锁，避免与其他账户变更形成交叉锁。
        await using (var cleanup = new MySqlCommand("""
            DELETE FROM auth_sessions WHERE expires_at < @now OR (revoked_at IS NOT NULL AND revoked_at < @now - INTERVAL 7 DAY)
            """, connection))
        {
            cleanup.Parameters.AddWithValue("@now", now);
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // 密码验证完成后再次核对当前账户，避免重置密码或停用后创建旧凭据的会话。
        await using (var current = new MySqlCommand("""
            SELECT password_hash FROM users WHERE id = @id AND enabled = 1 FOR UPDATE
            """, connection, transaction))
        {
            current.Parameters.AddWithValue("@id", id);
            var currentHash = await current.ExecuteScalarAsync(cancellationToken) as string;
            if (!string.Equals(currentHash, passwordHash, StringComparison.Ordinal)) return null;
        }

        var token = NewToken();
        var expires = now.AddHours(SessionHours(security));
        await using var insert = new MySqlCommand("""
            INSERT INTO auth_sessions (id, user_id, token_hash, expires_at, created_at)
            VALUES (@id, @userId, @hash, @expires, @now);
            UPDATE users SET last_login_at = @now, updated_at = @now WHERE id = @userId;
            """, connection, transaction);
        insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        insert.Parameters.AddWithValue("@userId", id);
        insert.Parameters.AddWithValue("@hash", PasswordHasher.Sha256Hex(token));
        insert.Parameters.AddWithValue("@expires", expires);
        insert.Parameters.AddWithValue("@now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new SessionLogin(new UserResponse(id, username, displayName, role, permissions), token,
            new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)));
    }

    public async Task<UserResponse?> FindByTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128) return null;
        var tokenHash = PasswordHasher.Sha256Hex(token);
        var now = DateTime.UtcNow;
        var cutoff = now - SessionActivityWriteInterval;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT u.id, u.username, u.display_name, u.role, r.permissions, s.last_seen_at
            FROM auth_sessions s
            JOIN users u ON u.id = s.user_id
            JOIN roles r ON r.id = u.role
            WHERE s.token_hash = @hash AND s.revoked_at IS NULL AND s.expires_at > @now AND u.enabled = 1
            LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@hash", tokenHash);
        command.Parameters.AddWithValue("@now", now);
        UserResponse? user = null;
        DateTime? lastSeenAt = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                var role = reader.GetString("role");
                user = new UserResponse(reader.GetGuid("id").ToString("D"), reader.GetString("username"),
                    reader.GetString("display_name"), role,
                    ParsePermissions(reader.GetString("permissions"), role));
                var lastSeenOrdinal = reader.GetOrdinal("last_seen_at");
                if (!reader.IsDBNull(lastSeenOrdinal))
                    lastSeenAt = reader.GetDateTime(lastSeenOrdinal);
            }
        }
        if (user is null || (lastSeenAt is { } seen && seen > cutoff)) return user;

        // 每次请求仍重新校验权限；并发请求只在活动时间需要刷新时写入。
        await using var touch = new MySqlCommand("""
            UPDATE auth_sessions SET last_seen_at = @now
            WHERE token_hash = @hash AND revoked_at IS NULL AND expires_at > @now
              AND (last_seen_at IS NULL OR last_seen_at <= @cutoff)
            """, connection);
        touch.Parameters.AddWithValue("@now", now);
        touch.Parameters.AddWithValue("@hash", tokenHash);
        touch.Parameters.AddWithValue("@cutoff", cutoff);
        await touch.ExecuteNonQueryAsync(cancellationToken);
        return user;
    }

    public async Task LogoutAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("UPDATE auth_sessions SET revoked_at = @now WHERE token_hash = @hash AND revoked_at IS NULL", connection);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@hash", PasswordHasher.Sha256Hex(token));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<UserAdminResponse>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, username, display_name, role, enabled, last_login_at, created_at
            FROM users ORDER BY CASE username WHEN 'sa' THEN 0 ELSE 1 END, created_at
            """, connection);
        var users = new List<UserAdminResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var lastLogin = reader.IsDBNull(reader.GetOrdinal("last_login_at")) ? (DateTimeOffset?)null :
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime("last_login_at"), DateTimeKind.Utc));
            users.Add(new UserAdminResponse(reader.GetGuid("id").ToString("D"), reader.GetString("username"),
                reader.GetString("display_name"), reader.GetString("role"), reader.GetBoolean("enabled"), lastLogin,
                new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime("created_at"), DateTimeKind.Utc))));
        }
        return users;
    }

    public async Task<UserAdminResponse> CreateUserAsync(CreateUserRequest request, string actor,
        CancellationToken cancellationToken = default)
    {
        var username = ValidateUsername(request.Username);
        var displayName = ValidateDisplayName(request.DisplayName);
        var password = ValidatePassword(request.Password);
        var role = request.Role?.Trim() ?? "";
        if (!PlatformRoles.All.Contains(role)) throw new ArgumentException("角色必须是客户视图、运维工程师或超级管理员。");
        var passwordHash = PasswordHasher.Hash(password);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = Guid.NewGuid().ToString("D");
        try
        {
            await using var command = new MySqlCommand("""
                INSERT INTO users (id, username, display_name, password_hash, role, enabled, created_at, updated_at)
                VALUES (@id, @username, @displayName, @password, @role, 1, @now, @now)
                """, connection, transaction);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@username", username);
            command.Parameters.AddWithValue("@displayName", displayName);
            command.Parameters.AddWithValue("@password", passwordHash);
            command.Parameters.AddWithValue("@role", role);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number is 1062)
        {
            throw new ArgumentException("用户名已存在。");
        }
        await AuditAsync(connection, transaction, actor, "user.create", username, $"role={role}", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new UserAdminResponse(id, username, displayName, role, true, null,
            new DateTimeOffset(DateTime.UtcNow, TimeSpan.Zero));
    }

    public async Task<bool> SetUserEnabledAsync(string id, bool enabled, string actor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        if (!enabled) await LockAdminChangesAsync(connection, transaction, cancellationToken);
        var target = await GetUserForMutationAsync(connection, transaction, id, cancellationToken);
        if (target is null) return false;
        if (!enabled && target.Value.Role == PlatformRoles.SuperAdmin && target.Value.Enabled)
            await EnsureAnotherAdminAsync(connection, transaction, cancellationToken);
        await using var command = new MySqlCommand("""
            UPDATE users SET enabled = @enabled, updated_at = @now WHERE id = @id;
            UPDATE auth_sessions SET revoked_at = @now WHERE user_id = @id AND revoked_at IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("@enabled", enabled);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, transaction, actor, enabled ? "user.enable" : "user.disable", target.Value.Username, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DeleteUserAsync(string id, string actor, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await LockAdminChangesAsync(connection, transaction, cancellationToken);
        var target = await GetUserForMutationAsync(connection, transaction, id, cancellationToken);
        if (target is null) return false;
        if (target.Value.Username == "sa") throw new ArgumentException("内置超级账号 sa 不能删除。");
        if (target.Value.Role == PlatformRoles.SuperAdmin && target.Value.Enabled)
            await EnsureAnotherAdminAsync(connection, transaction, cancellationToken);
        await using var command = new MySqlCommand("DELETE FROM users WHERE id = @id", connection, transaction);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, transaction, actor, "user.delete", target.Value.Username, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ResetPasswordAsync(string id, string password, string actor,
        CancellationToken cancellationToken = default)
    {
        var passwordHash = PasswordHasher.Hash(ValidatePassword(password));
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var target = await GetUserForMutationAsync(connection, transaction, id, cancellationToken);
        if (target is null) return false;
        await using var command = new MySqlCommand("""
            UPDATE users SET password_hash = @password, updated_at = @now WHERE id = @id;
            UPDATE auth_sessions SET revoked_at = @now WHERE user_id = @id AND revoked_at IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("@password", passwordHash);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, transaction, actor, "user.password.reset", target.Value.Username, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<(string Username, string Role, bool Enabled)?> GetUserForMutationAsync(
        MySqlConnection connection, MySqlTransaction transaction, string id, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(
            "SELECT username, role, enabled FROM users WHERE id = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetString("username"), reader.GetString("role"), reader.GetBoolean("enabled"));
    }

    private static async Task LockAdminChangesAsync(MySqlConnection connection, MySqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        // 所有可能减少启用管理员的操作先锁同一个内置角色，再锁各自的目标账户。
        await using var command = new MySqlCommand(
            "SELECT id FROM roles WHERE id = @role FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("@role", PlatformRoles.SuperAdmin);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new InvalidOperationException("超级管理员角色尚未初始化。");
    }

    private static async Task EnsureAnotherAdminAsync(MySqlConnection connection, MySqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM users WHERE role = @role AND enabled = 1", connection, transaction);
        command.Parameters.AddWithValue("@role", PlatformRoles.SuperAdmin);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) <= 1)
            throw new ArgumentException("至少需要保留一个启用的超级管理员。");
    }

    private static async Task AuditAsync(MySqlConnection connection, MySqlTransaction transaction,
        string actor, string action, string target,
        string? detail, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand("""
            INSERT INTO audit_logs (actor, action, target, detail, created_at)
            VALUES (@actor, @action, @target, @detail, @now)
            """, connection, transaction);
        command.Parameters.AddWithValue("@actor", actor);
        command.Parameters.AddWithValue("@action", action);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@detail", detail ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static IReadOnlyList<string> ParsePermissions(string json, string role)
    {
        try
        {
            var values = JsonSerializer.Deserialize<string[]>(json) ?? [];
            if (values.Length > 0) return values;
        }
        catch (JsonException) { }
        return PermissionCatalog.ForRole(role);
    }

    private static int SessionHours(SecurityOptions options) =>
        Math.Clamp(options.SessionHours, 1, (int)SessionLifetimeGuard.TotalHours);

    private static string NewToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string ValidateUsername(string? username)
    {
        username = username?.Trim() ?? "";
        if (!UsernamePattern().IsMatch(username))
            throw new ArgumentException("用户名需为 2–32 位字母、数字、点、下划线或横线。");
        return username;
    }

    private static string ValidateDisplayName(string? displayName)
    {
        displayName = displayName?.Trim() ?? "";
        if (displayName.Length is < 1 or > 40) throw new ArgumentException("显示名称需为 1–40 个字符。");
        return displayName;
    }

    private static string ValidatePassword(string? password)
    {
        if (password is null || password.Length is < 4 or > MaxPasswordLength)
            throw new ArgumentException("密码长度需为 4–128 位。");
        return password;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{2,32}$")]
    private static partial Regex UsernamePattern();
}
