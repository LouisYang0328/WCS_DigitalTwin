using System.Diagnostics;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;

namespace WcsGateway.Data;

/// <summary>连接后枚举目标服务器上的数据库/服务名,供配置表单下拉选择。</summary>
public sealed record IntegrationCatalogResult(bool Success, string Message, string[] Databases, long ElapsedMs);

/// <summary>
/// 数据库清单探测。与连通性测试同约束:只读查询元数据、统一超时、
/// 不写任何配置、失败信息面向现场排障且不回传连接串与密码。
/// MySQL 查 INFORMATION_SCHEMA.SCHEMATA;SQL Server 查 sys.databases;
/// Oracle 查 v$services(无权限时回退当前连接的服务名);Redis 逻辑库固定 0-15,不提供枚举。
/// </summary>
public sealed class IntegrationDatabaseCatalog
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static readonly HashSet<string> MySqlSystemSchemata =
        new(StringComparer.OrdinalIgnoreCase) { "information_schema", "mysql", "performance_schema", "sys" };

    private static readonly HashSet<string> SqlServerSystemDatabases =
        new(StringComparer.OrdinalIgnoreCase) { "master", "tempdb", "model", "msdb" };

    public async Task<IntegrationCatalogResult> ListAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Timeout);
            var names = config.Type switch
            {
                IntegrationTypes.MySql => await ListMySqlAsync(config, linked.Token),
                IntegrationTypes.SqlServer => await ListSqlServerAsync(config, linked.Token),
                IntegrationTypes.Oracle => await ListOracleAsync(config, linked.Token),
                _ => throw new ArgumentException("Redis 逻辑库编号固定为 0-15,无需从服务器获取。")
            };
            var noun = config.Type == IntegrationTypes.Oracle ? "服务" : "数据库";
            var message = names.Length == 0
                ? $"连接成功,但没有可选择的{noun}(可能账号权限不足或该实例没有业务库)。"
                : $"已获取 {names.Length} 个{noun},请在下拉框中选择。";
            return new IntegrationCatalogResult(true, message, names, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new IntegrationCatalogResult(false, $"连接超时({Timeout.TotalSeconds:0} 秒),请确认主机、端口与网络可达性。",
                [], watch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new IntegrationCatalogResult(false, IntegrationTester.FriendlyError(ex), [], watch.ElapsedMilliseconds);
        }
    }

    private static async Task<string[]> ListMySqlAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = config.Host,
            Port = (uint)config.Port,
            UserID = config.Username,
            Password = config.Password,
            ConnectionTimeout = (uint)Timeout.TotalSeconds,
            CharacterSet = "utf8mb4"
        };
        // 不指定 Database:即使当前填的库名有误,也能连上实例枚举全部库。
        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!MySqlSystemSchemata.Contains(name)) names.Add(name);
        }
        return names.ToArray();
    }

    private static async Task<string[]> ListSqlServerAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{config.Host},{config.Port}",
            InitialCatalog = "master",
            UserID = config.Username,
            Password = config.Password,
            ConnectTimeout = (int)Timeout.TotalSeconds,
            Encrypt = false,
            TrustServerCertificate = true
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT name FROM sys.databases WHERE state = 0 ORDER BY name", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var names = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (!SqlServerSystemDatabases.Contains(name)) names.Add(name);
        }
        return names.ToArray();
    }

    private static async Task<string[]> ListOracleAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        // Oracle 的服务名是连接串的一部分,必须先有一个能连上的服务名才能列出该实例注册的服务。
        if (string.IsNullOrWhiteSpace(config.Database))
            throw new ArgumentException("Oracle 需先填写一个可连接的服务名 / SID,再获取该实例的服务列表。");

        var dataSource =
            $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={config.Host})(PORT={config.Port}))" +
            $"(CONNECT_DATA=(SERVICE_NAME={config.Database})))";
        var builder = new OracleConnectionStringBuilder
        {
            DataSource = dataSource,
            UserID = config.Username,
            Password = config.Password,
            ConnectionTimeout = (int)Timeout.TotalSeconds,
            ValidateConnection = true
        };
        await using var connection = new OracleConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM v$services ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var names = new List<string>();
            while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
            return names.Count > 0 ? names.ToArray() : [config.Database];
        }
        catch (OracleException)
        {
            // 普通账号常无 v$services 权限;至少回显当前连接的服务名,功能不报错。
            return [config.Database];
        }
    }
}
