using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Oracle.ManagedDataAccess.Client;

namespace WcsGateway.Data;

/// <summary>
/// 集成互联连通性测试。仅做建连与最小探测(SELECT 1 / PING),不执行任何写操作;
/// 所有探测受统一超时约束,失败信息面向现场排障,不回传连接串与密码。
/// </summary>
public sealed class IntegrationTester
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    public async Task<IntegrationTestResult> TestAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Timeout);
            var detail = config.Type switch
            {
                IntegrationTypes.MySql => await TestMySqlAsync(config, linked.Token),
                IntegrationTypes.SqlServer => await TestSqlServerAsync(config, linked.Token),
                IntegrationTypes.Oracle => await TestOracleAsync(config, linked.Token),
                IntegrationTypes.Redis => await TestRedisAsync(config, linked.Token),
                _ => throw new ArgumentException($"不支持的集成类型:{config.Type}")
            };
            return new IntegrationTestResult(true, detail, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new IntegrationTestResult(false, $"连接超时({Timeout.TotalSeconds:0} 秒),请确认主机、端口与网络可达性。", watch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new IntegrationTestResult(false, FriendlyError(ex), watch.ElapsedMilliseconds);
        }
    }

    private static async Task<string> TestMySqlAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = config.Host,
            Port = (uint)config.Port,
            Database = config.Database,
            UserID = config.Username,
            Password = config.Password,
            ConnectionTimeout = (uint)Timeout.TotalSeconds,
            CharacterSet = "utf8mb4"
        };
        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);
        return $"连接成功,MySQL {connection.ServerVersion},数据库 {config.Database} 可用。";
    }

    private static async Task<string> TestSqlServerAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"{config.Host},{config.Port}",
            InitialCatalog = config.Database,
            UserID = config.Username,
            Password = config.Password,
            ConnectTimeout = (int)Timeout.TotalSeconds,
            // 现场实例常无受信证书,连通性测试以可达为优先;加密由 DBA 在实例侧强制。
            Encrypt = false,
            TrustServerCertificate = true
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT 1", connection);
        await command.ExecuteScalarAsync(cancellationToken);
        return $"连接成功,SQL Server {connection.ServerVersion},数据库 {config.Database} 可用。";
    }

    private static async Task<string> TestOracleAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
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
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM DUAL";
        await command.ExecuteScalarAsync(cancellationToken);
        return $"连接成功,Oracle {connection.ServerVersion},服务 {config.Database} 可用。";
    }

    /// <summary>
    /// Redis 用最小 RESP 客户端:AUTH(可选)→ SELECT(可选)→ PING。
    /// 仅用于连通性验证,不引入完整客户端依赖,不读取任何业务数据。
    /// </summary>
    private static async Task<string> TestRedisAsync(IntegrationConfig config, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(config.Host, config.Port, cancellationToken);
        await using var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

        if (!string.IsNullOrEmpty(config.Password))
        {
            // ACL 场景(6.0+)带用户名;旧版仅密码。RESP 数组逐参数发送,避免注入。
            var authArgs = string.IsNullOrEmpty(config.Username)
                ? new[] { "AUTH", config.Password }
                : new[] { "AUTH", config.Username, config.Password };
            var reply = await SendAsync(stream, reader, authArgs, cancellationToken);
            if (reply.StartsWith('-'))
                throw new InvalidOperationException($"Redis 认证失败:{reply[1..].Trim()}");
        }
        if (int.TryParse(config.Database, out var dbIndex) && dbIndex > 0)
        {
            var reply = await SendAsync(stream, reader, ["SELECT", dbIndex.ToString()], cancellationToken);
            if (reply.StartsWith('-'))
                throw new InvalidOperationException($"Redis 选择逻辑库失败:{reply[1..].Trim()}");
        }
        var pong = await SendAsync(stream, reader, ["PING"], cancellationToken);
        if (!pong.StartsWith("+PONG", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"目标端口未按 Redis 协议应答:{pong.Trim()}");
        return $"连接成功,Redis 应答 PONG{(dbIndex > 0 ? $",逻辑库 {dbIndex} 可用" : "")}。";
    }

    private static async Task<string> SendAsync(Stream stream, StreamReader reader,
        IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder().Append('*').Append(args.Count).Append("\r\n");
        foreach (var arg in args)
            builder.Append('$').Append(Encoding.UTF8.GetByteCount(arg)).Append("\r\n").Append(arg).Append("\r\n");
        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        return await reader.ReadLineAsync(cancellationToken) ?? "";
    }

    // 供数据库清单探测复用:同一套面向现场的错误文案,不回传连接串与密码。
    internal static string FriendlyError(Exception ex) => ex switch
    {
        SocketException socket => $"网络不可达:{socket.Message}",
        MySqlException mysql => $"MySQL 连接失败:{mysql.Message}",
        SqlException sql => $"SQL Server 连接失败:{sql.Message}",
        OracleException oracle => $"Oracle 连接失败:{oracle.Message}",
        InvalidOperationException invalid => invalid.Message,
        _ => $"连接失败:{ex.Message}"
    };
}
