using System.Text.RegularExpressions;

namespace WcsGateway.Data;

/// <summary>
/// 集成互联目标类型:关系数据库与缓存。类型的默认端口/必填字段由
/// <see cref="IntegrationTypes"/> 统一定义,校验与前端提示共用一份约定。
/// </summary>
public static class IntegrationTypes
{
    public const string MySql = "mysql";
    public const string SqlServer = "sqlserver";
    public const string Oracle = "oracle";
    public const string Redis = "redis";

    public static readonly string[] All = [MySql, SqlServer, Oracle, Redis];

    public static string Normalize(string? type) => (type ?? "").Trim().ToLowerInvariant();

    public static bool IsSupported(string type) => All.Contains(Normalize(type));

    public static int DefaultPort(string type) => Normalize(type) switch
    {
        MySql => 3306,
        SqlServer => 1433,
        Oracle => 1521,
        Redis => 6379,
        _ => 0
    };

    public static string Label(string type) => Normalize(type) switch
    {
        MySql => "MySQL",
        SqlServer => "SQL Server",
        Oracle => "Oracle",
        Redis => "Redis",
        _ => type
    };

    /// <summary>该类型是否需要数据库名/服务名(Oracle 为 Service Name,Redis 为逻辑库编号)。</summary>
    public static bool RequiresDatabase(string type) => Normalize(type) is MySql or SqlServer or Oracle;

    /// <summary>该类型是否支持"连接后枚举数据库/服务名列表"供表单选择。</summary>
    public static bool SupportsCatalog(string type) => Normalize(type) is MySql or SqlServer or Oracle;
}

/// <summary>
/// 一条集成互联配置。密码仅服务端保存,任何接口响应都不回传明文;
/// 前端凭 <see cref="IntegrationSummary.HasPassword"/> 显示掩码。
/// </summary>
public sealed record IntegrationConfig
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = IntegrationTypes.MySql;
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; }
    public string Database { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string Remark { get; init; } = "";
}

/// <summary>对外下发的脱敏摘要,绝不含密码。</summary>
public sealed record IntegrationSummary
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public string TypeLabel { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Database { get; init; } = "";
    public string Username { get; init; } = "";
    public bool HasPassword { get; init; }
    public bool Enabled { get; init; } = true;
    public string Remark { get; init; } = "";

    public static IntegrationSummary From(IntegrationConfig config) => new()
    {
        Id = config.Id,
        Name = config.Name,
        Type = config.Type,
        TypeLabel = IntegrationTypes.Label(config.Type),
        Host = config.Host,
        Port = config.Port,
        Database = config.Database,
        Username = config.Username,
        HasPassword = !string.IsNullOrEmpty(config.Password),
        Enabled = config.Enabled,
        Remark = config.Remark
    };
}

/// <summary>新增/修改请求。更新时密码留空表示保持原密码。</summary>
public sealed class IntegrationRequest
{
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? Database { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Remark { get; set; }
}

public sealed record IntegrationTestResult(bool Success, string Message, long ElapsedMs);

public static partial class IntegrationRequestValidator
{
    /// <summary>
    /// 校验并归一化请求为持久化配置。keepPassword 用于更新时保留原密码。
    /// 抛出 <see cref="ArgumentException"/> 由全局中间件转 400。
    /// </summary>
    public static IntegrationConfig Validate(IntegrationRequest request, string id, string? keepPassword = null)
    {
        var type = IntegrationTypes.Normalize(request.Type);
        if (!IntegrationTypes.IsSupported(type))
            throw new ArgumentException($"不支持的集成类型,可选:{string.Join("/", IntegrationTypes.All)}。");

        var name = (request.Name ?? "").Trim();
        if (name.Length is < 1 or > 40)
            throw new ArgumentException("名称必填且不超过 40 个字符。");

        var host = (request.Host ?? "").Trim();
        if (host.Length is < 1 or > 255 || !HostPattern().IsMatch(host))
            throw new ArgumentException("主机地址必填,仅支持 IP、主机名或域名。");

        var port = request.Port ?? IntegrationTypes.DefaultPort(type);
        if (port is < 1 or > 65535)
            throw new ArgumentException("端口必须在 1-65535 之间。");

        var database = (request.Database ?? "").Trim();
        if (IntegrationTypes.RequiresDatabase(type) && database.Length == 0)
            throw new ArgumentException(type == IntegrationTypes.Oracle
                ? "Oracle 需要填写服务名(Service Name)或 SID。"
                : "该类型需要填写数据库名。");
        if (type == IntegrationTypes.Redis && database.Length > 0 &&
            (!int.TryParse(database, out var dbIndex) || dbIndex is < 0 or > 15))
            throw new ArgumentException("Redis 逻辑库编号为 0-15 的整数,留空默认为 0。");
        if (database.Length > 128)
            throw new ArgumentException("数据库名/服务名不超过 128 个字符。");

        var username = (request.Username ?? "").Trim();
        if (IntegrationTypes.RequiresDatabase(type) && username.Length == 0)
            throw new ArgumentException("该类型需要填写用户名。");
        if (username.Length > 128)
            throw new ArgumentException("用户名不超过 128 个字符。");

        // 密码:显式传入则更新;留空且存在原密码则保留(Redis/无认证场景允许为空)。
        var password = request.Password ?? "";
        if (password.Length == 0 && keepPassword is not null) password = keepPassword;
        if (password.Length > 256)
            throw new ArgumentException("密码不超过 256 个字符。");

        var remark = (request.Remark ?? "").Trim();
        if (remark.Length > 200)
            throw new ArgumentException("备注不超过 200 个字符。");

        return new IntegrationConfig
        {
            Id = id,
            Name = name,
            Type = type,
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            Password = password,
            Enabled = request.Enabled,
            Remark = remark
        };
    }

    /// <summary>
    /// 数据库清单探测的专用校验:此时表单可能尚未填写名称/数据库名,也不写入任何配置,
    /// 只校验"能否连到实例"所需的最小字段;密码可由已保存配置补齐(留空保持原密码)。
    /// </summary>
    public static IntegrationConfig ValidateCatalog(IntegrationRequest request, string? keepPassword = null)
    {
        var type = IntegrationTypes.Normalize(request.Type);
        if (!IntegrationTypes.SupportsCatalog(type))
            throw new ArgumentException("该类型不支持连接后获取数据库列表,只有 MySQL / SQL Server / Oracle 可用。");

        var host = (request.Host ?? "").Trim();
        if (host.Length is < 1 or > 255 || !HostPattern().IsMatch(host))
            throw new ArgumentException("请先填写合法的主机地址(IP、主机名或域名)。");

        var port = request.Port ?? IntegrationTypes.DefaultPort(type);
        if (port is < 1 or > 65535)
            throw new ArgumentException("端口必须在 1-65535 之间。");

        var username = (request.Username ?? "").Trim();
        if (username.Length == 0)
            throw new ArgumentException("请先填写数据库用户名。");
        if (username.Length > 128)
            throw new ArgumentException("用户名不超过 128 个字符。");

        var password = request.Password ?? "";
        if (password.Length == 0 && keepPassword is not null) password = keepPassword;
        if (password.Length > 256)
            throw new ArgumentException("密码不超过 256 个字符。");

        // Oracle 的服务名是连接串的一部分,必须有一个可连接的服务名才能枚举。
        var database = (request.Database ?? "").Trim();
        if (type == IntegrationTypes.Oracle && database.Length == 0)
            throw new ArgumentException("Oracle 需先填写一个可连接的服务名 / SID,再获取该实例的服务列表。");

        return new IntegrationConfig
        {
            Id = "catalog",
            Type = type,
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            Password = password
        };
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]+$")]
    private static partial Regex HostPattern();
}
