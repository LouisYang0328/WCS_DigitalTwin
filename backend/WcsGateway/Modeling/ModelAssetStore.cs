using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MySqlConnector;
using WcsGateway.Data;
using WcsGateway.Configuration;

namespace WcsGateway.Modeling;

/// <summary>
/// 建模资产库:CAD/照片原件落 data/projects/{code}/modeling/(不经静态路径,内容经鉴权接口下发),
/// 元数据入 model_assets。上传先写临时文件、校验后原子转正;同项目内相同哈希去重,
/// 避免同一张图纸被反复上传占满磁盘。数据库写入失败时会删除文件,不留孤立资产。
/// </summary>
public sealed partial class ModelAssetStore
{
    public static readonly IReadOnlyDictionary<string, string[]> AllowedExtensions =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["dxf"] = [".dxf"],
            ["photo"] = [".jpg", ".jpeg", ".png"],
            ["photo-evidence"] = [".png"]
        };

    private readonly PlatformDatabase _database;
    private readonly ModelingOptions _options;
    private readonly string _projectsRoot;

    public ModelAssetStore(PlatformDatabase database, ModelingOptions options, string projectsRoot)
    {
        _database = database;
        _options = options;
        _projectsRoot = projectsRoot;
    }

    /// <summary>展示名保留原文件名(中文可用),物理名一律 ASCII 消毒并带扩展名。</summary>
    public static string SanitizeFileName(string? displayName)
    {
        var name = Path.GetFileName(displayName ?? "");
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var stem = UnsafeChars().Replace(Path.GetFileNameWithoutExtension(name), "-").Trim('-', '.');
        if (stem.Length > 60) stem = stem[..60].TrimEnd('-', '.');
        if (stem.Length == 0) stem = "asset";
        return stem + extension;
    }

    public async Task<IReadOnlyList<ModelAsset>> ListAsync(string project, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, project_code, kind, display_name, file_name, size_bytes, sha256, content_type,
                   storage_path, uploaded_by, created_at
            FROM model_assets WHERE project_code = @project ORDER BY created_at DESC
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        var assets = new List<ModelAsset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) assets.Add(Read(reader));
        return assets;
    }

    public async Task<ModelAsset?> GetAsync(string project, string id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, project_code, kind, display_name, file_name, size_bytes, sha256, content_type,
                   storage_path, uploaded_by, created_at
            FROM model_assets WHERE project_code = @project AND id = @id LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public string? ResolvePath(ModelAsset asset)
    {
        var path = Path.GetFullPath(Path.Combine(_projectsRoot, asset.StoragePath));
        var root = Path.GetFullPath(_projectsRoot) + Path.DirectorySeparatorChar;
        // 存储路径来自数据库,仍按"必须在项目数据根内"复核一次,防止越界读取。
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(path) ? path : null;
    }

    public async Task<ModelAsset> UploadAsync(string project, string kind, string displayName, string? contentType,
        Stream content, string actor, CancellationToken cancellationToken = default)
    {
        kind = (kind ?? "").Trim().ToLowerInvariant();
        if (!AllowedExtensions.TryGetValue(kind, out var extensions))
            throw new ArgumentException($"资产类型只能是 {string.Join(" / ", AllowedExtensions.Keys)}。");
        var extension = Path.GetExtension(displayName ?? "").ToLowerInvariant();
        if (!extensions.Contains(extension))
            throw new ArgumentException($"{kind} 资产只允许 {string.Join(" / ", extensions)} 格式。");
        var existingCount = await CountAsync(project, cancellationToken);
        if (existingCount >= _options.MaxAssetsPerProject)
            throw new ArgumentException($"项目资产数量已达上限({_options.MaxAssetsPerProject})。");

        var directory = Path.Combine(_projectsRoot, project, "modeling", "assets");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".upload-{Guid.NewGuid():N}{extension}");
        string hash;
        long size;
        try
        {
            (hash, size) = await CopyHashedAsync(content, temporary, cancellationToken);
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            throw;
        }
        if (size == 0)
        {
            File.Delete(temporary);
            throw new ArgumentException("不能上传空文件。");
        }

        if (kind is "photo" or "photo-evidence")
        {
            if (size < 8) { File.Delete(temporary); throw new ArgumentException("图片文件内容不完整。"); }
            var header = new byte[8];
            await using (var file = File.OpenRead(temporary)) await file.ReadExactlyAsync(header, cancellationToken);
            var png = header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var jpeg = header[0] == 255 && header[1] == 216 && header[2] == 255;
            if ((extension == ".png" && !png) || (extension != ".png" && !jpeg))
            {
                File.Delete(temporary);
                throw new ArgumentException("图片内容与扩展名不符，仅支持真实 PNG/JPEG 图片。");
            }
            contentType = png ? "image/png" : "image/jpeg";
        }

        var duplicate = await FindByHashAsync(project, kind, hash, cancellationToken);
        if (duplicate is not null)
        {
            File.Delete(temporary);
            return duplicate;
        }

        var id = Guid.NewGuid().ToString("D");
        var fileName = SanitizeFileName(displayName);
        var finalName = $"{id}{extension}";
        var final = Path.Combine(directory, finalName);
        File.Move(temporary, final);
        var storagePath = Path.Combine(project, "modeling", "assets", finalName);
        try
        {
            await using var connection = await _database.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand("""
                INSERT INTO model_assets
                (id, project_code, kind, display_name, file_name, size_bytes, sha256, content_type,
                 storage_path, uploaded_by, created_at)
                VALUES (@id, @project, @kind, @displayName, @fileName, @size, @sha256, @contentType,
                        @storagePath, @actor, @now)
                """, connection);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@project", project);
            command.Parameters.AddWithValue("@kind", kind);
            command.Parameters.AddWithValue("@displayName", Limit(Path.GetFileName(displayName), 120));
            command.Parameters.AddWithValue("@fileName", fileName);
            command.Parameters.AddWithValue("@size", size);
            command.Parameters.AddWithValue("@sha256", hash);
            command.Parameters.AddWithValue("@contentType", Limit(contentType ?? "", 80));
            command.Parameters.AddWithValue("@storagePath", storagePath);
            command.Parameters.AddWithValue("@actor", actor);
            command.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            // 文件已转正但元数据没写进去:删文件,避免"磁盘有、系统不知道"的孤立资产。
            if (File.Exists(final)) File.Delete(final);
            throw;
        }
        return new ModelAsset(id, project, kind, Limit(Path.GetFileName(displayName), 120), fileName, size, hash,
            Limit(contentType ?? "", 80), storagePath, actor, DateTimeOffset.UtcNow);
    }

    private async Task<int> CountAsync(string project, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM model_assets WHERE project_code = @project", connection);
        command.Parameters.AddWithValue("@project", project);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task<ModelAsset?> FindByHashAsync(string project, string kind, string hash, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand("""
            SELECT id, project_code, kind, display_name, file_name, size_bytes, sha256, content_type,
                   storage_path, uploaded_by, created_at
            FROM model_assets WHERE project_code = @project AND kind = @kind AND sha256 = @hash LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("@project", project);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@kind", kind);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private async Task<(string Hash, long Size)> CopyHashedAsync(Stream input, string path,
        CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > _options.MaxAssetBytes)
                throw new ArgumentException($"资产超过大小上限({_options.MaxAssetBytes / 1024 / 1024} MB)。");
            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        await output.FlushAsync(cancellationToken);
        return (Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(), total);
    }

    private static ModelAsset Read(MySqlDataReader reader) => new(
        reader.GetGuid("id").ToString("D"), reader.GetString("project_code"), reader.GetString("kind"),
        reader.GetString("display_name"), reader.GetString("file_name"), reader.GetInt64("size_bytes"),
        reader.GetString("sha256"), reader.GetString("content_type"), reader.GetString("storage_path"),
        reader.GetString("uploaded_by"), reader.GetDateTime("created_at"));

    private static string Limit(string? value, int length) =>
        string.IsNullOrEmpty(value) ? "" : value.Length <= length ? value : value[..length];

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex UnsafeChars();
}
