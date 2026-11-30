using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using WcsGateway.Configuration;
using WcsGateway.Data;
using WcsGateway.Modeling;
using WcsGateway.S7;
using WcsGateway.S7.Profiles;
using WcsGateway.Security;

var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "backend", "WcsGateway", "config", "plc-profiles.json")))
    directory = directory.Parent;
var root = directory?.FullName ?? throw new InvalidOperationException("Run this check from inside the repository.");

var dashboardJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var dashboardDefaults = JsonSerializer.Deserialize<DashboardPanelRequest[]>(DashboardDefaults.PanelsJson, dashboardJsonOptions)!;
Equal(10, dashboardDefaults.Single(panel => panel.Id == "capacity-pressure").Order, "Default capacity pressure panel order");
var legacyPanel = dashboardDefaults.Single(panel => panel.Id == "task-trend");
Equal<int?>(null, legacyPanel.Span, "Legacy dashboard leaves layout optional");
Equal<int?>(null, legacyPanel.Days, "Legacy dashboard leaves history window optional");
var dashboardPanels = new[]
{
    legacyPanel with { Span = 8, Height = "tall", Days = 3 },
    dashboardDefaults.Single(panel => panel.Id == "alarm-list") with { Limit = 8 },
    dashboardDefaults.Single(panel => panel.Id == "cell-data") with { Chart = "stacked" }
};
var restoredDashboardPanels = JsonSerializer.Deserialize<DashboardPanelRequest[]>(
    JsonSerializer.Serialize(dashboardPanels, dashboardJsonOptions), dashboardJsonOptions)!;
for (var index = 0; index < dashboardPanels.Length; index++)
    Equal(dashboardPanels[index], restoredDashboardPanels[index], "Dashboard panel display options JSON round trip");

var dashboardStore = new DashboardConfigStore(new PlatformDatabase(new MySqlOptions(), new SecurityOptions(),
    NullLogger<PlatformDatabase>.Instance));
foreach (var invalidPanel in new[]
{
    legacyPanel with { Span = 5 }, legacyPanel with { Height = "short" }, legacyPanel with { Days = 2 },
    legacyPanel with { Limit = 3 }, dashboardPanels[1] with { Limit = 6 }, dashboardPanels[1] with { Days = 3 }
})
{
    var invalidConfig = new DashboardConfigRequest("看板", 2, 1600, 98, 85, [invalidPanel]);
    Throws<ArgumentException>(() => dashboardStore.SaveAsync(invalidConfig, "test", "default").GetAwaiter().GetResult(),
        "Unsupported dashboard display option must fail before storage");
}
Console.WriteLine("PASS: Dashboard defaults, display options JSON round trip and invalid option rejection.");

var profilePath = Path.Combine(root, "backend", "WcsGateway", "config", "plc-profiles.json");
var profiles = new S7ProfileRegistry(profilePath);
var tc = profiles.Get("tc") ?? throw new InvalidOperationException("TC profile missing.");

Equal(29, tc.Tags.Count, "TC feedback count");
Equal(2000, tc.DefaultDbNumber, "TC default DB");
Equal(0, tc.DefaultStartAddress, "TC default start");
Equal(70, tc.ReadLength, "TC complete read range");
Equal(500, tc.DefaultPollIntervalMs, "TC polling default");
Equal(0, profiles.Decode("raw", new byte[1], 0).Count, "RAW must not fabricate tags");

// Verify decoding and full unsigned range independently of the profile's actual offsets.
var bytes = new byte[70];
BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(0), 0xA1B2);
BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), uint.MaxValue);
BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(50), 12345678);
BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(54), 87654321);
BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(58), 70000);
bytes[62] = 0xFF;
bytes[63] = 0xFF;
BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(64), 0x1122);
BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(66), 0xCCDDEEFF);
var tags = profiles.Decode("tc", bytes, 100).ToDictionary(tag => tag.Name);
Equal(29, tags.Count, "Complete feedback decode");
Equal(0xA1B2u, tags["PLC_HEARTBEAT"].Value, "UInt16 byte order");
Equal(uint.MaxValue, tags["PLC_TASK"].Value, "UInt32 full range");
Equal(12345678u, tags["PLC_LOCATX"].Value, "Walking offset 50");
Equal(87654321u, tags["PLC_LOCATY"].Value, "Lift offset 54");
Equal(70000u, tags["PLC_LOCATZ"].Value, "Fork offset 58");
Equal(0x1122u, tags["PLC_RELEASEFINISH"].Value, "Reserved-byte gap then release offset 64");
Equal(0xCCDDEEFFu, tags["PLC_TASKNO"].Value, "Second task offset 66");
Equal("DBW100", tags["PLC_HEARTBEAT"].Address, "Shifted word address");
Equal("DBD166", tags["PLC_TASKNO"].Address, "Shifted dword address");
Throws<ArgumentException>(() => profiles.Decode("tc", new byte[69], 0), "Short read must fail as a whole");
Throws<ArgumentException>(() => profiles.Decode("tc", bytes, 65500), "DB end overflow");
Throws<ArgumentException>(() => profiles.Decode("missing", bytes, 0), "Unknown decoder");
Throws<ArgumentOutOfRangeException>(() => TcTagDecoder.ReadUInt32BigEndian(bytes, int.MaxValue), "Offset arithmetic overflow");

// S7 STRING keeps its leading zeroes and rejects malformed wire headers instead
// of replacing invalid bytes or exposing a partially decoded successful block.
var stringBytes = new byte[12];
stringBytes[0] = 10;
stringBytes[1] = 10;
System.Text.Encoding.ASCII.GetBytes("0000123456").CopyTo(stringBytes, 2);
Equal("0000123456", TcTagDecoder.ReadS7String(stringBytes, 0, 10), "S7 String preserves leading zeroes");
Equal("", TcTagDecoder.ReadS7String(new byte[] { 10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 0, 10), "Empty S7 String");
var badString = stringBytes.ToArray();
badString[0] = 9;
Throws<ArgumentException>(() => TcTagDecoder.ReadS7String(badString, 0, 10), "S7 String header capacity mismatch");
badString[0] = 10;
badString[1] = 11;
Throws<ArgumentException>(() => TcTagDecoder.ReadS7String(badString, 0, 10), "S7 String length exceeds capacity");
badString[1] = 1;
badString[2] = 0x80;
Throws<ArgumentException>(() => TcTagDecoder.ReadS7String(badString, 0, 10), "S7 String rejects non-ASCII wire bytes");
Throws<ArgumentOutOfRangeException>(() => TcTagDecoder.ReadS7String(new byte[11], 0, 10), "S7 String truncated capacity");
Throws<ArgumentOutOfRangeException>(() => TcTagDecoder.ReadS7String(stringBytes, int.MaxValue, 10), "S7 String offset overflow");
Throws<ArgumentOutOfRangeException>(() => TcTagDecoder.ReadS7String(stringBytes, 0, 255), "S7 String capacity limit");

var quick = ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Name = "TC01", IpAddress = "192.0.2.10", ProfileId = "tc"
}, profiles);
Equal(1, quick.Blocks.Count, "Profile provision creates one block");
Equal("tc", quick.Blocks[0].Decoder, "Profile provision decoder");
Equal(70, quick.Blocks[0].ReadLength, "Profile provision read length");
Equal(102, quick.Port, "Profile provision standard S7 port");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Name = "TC01", IpAddress = "192.0.2.10", Blocks = []
}, profiles), "Existing empty block contract");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Name = "TC01", IpAddress = "192.0.2.10", ProfileId = "missing"
}, profiles), "Unknown profile provisioning");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Name = "TC01", IpAddress = "192.0.2.10",
    Blocks = [new() { Name = "Truncated TC", ReadLength = 69 }]
}, profiles), "TC block must cover all signals");

// Modbus TCP protocol validation: station address, register areas and byte-count rules.
var modbus = ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB01", IpAddress = "192.0.2.20", Port = 502, UnitId = 3,
    Blocks = [new() { Name = "保持寄存器", Area = "holding", StartAddress = 100, ReadLength = 70, Decoder = "tc" }]
}, profiles);
Equal("modbus-tcp", modbus.Protocol, "Modbus protocol id");
Equal(3, modbus.UnitId, "Modbus unit id");
Equal(0, modbus.Rack, "Modbus rack unused");
Equal("Modbus TCP", modbus.CpuType, "Modbus CPU placeholder");
Equal(0, modbus.Blocks[0].DbNumber, "Modbus DB number unused");
Equal("holding", modbus.Blocks[0].Area, "Modbus holding area");
Equal(29, profiles.Decode(modbus.Blocks[0].Decoder, bytes, 0).Count, "Modbus block decodes like S7 bytes");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB02", IpAddress = "192.0.2.21", UnitId = 300,
    Blocks = [new() { Name = "HR", Area = "holding", ReadLength = 32, Decoder = "raw" }]
}, profiles), "Modbus unit id range");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB03", IpAddress = "192.0.2.22",
    Blocks = [new() { Name = "HR", Area = "holding", ReadLength = 31, Decoder = "raw" }]
}, profiles), "Modbus register read length must be even");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB04", IpAddress = "192.0.2.23",
    Blocks = [new() { Name = "DB?", Area = "db", DbNumber = 600, ReadLength = 32, Decoder = "raw" }]
}, profiles), "Modbus rejects the S7 db area");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB05", IpAddress = "192.0.2.24",
    Blocks = [new() { Name = "HR", Area = "holding", StartAddress = 65530, ReadLength = 32, Decoder = "raw" }]
}, profiles), "Modbus register range overflow");
Throws<ArgumentException>(() => ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-plus", Name = "MB06", IpAddress = "192.0.2.25",
    Blocks = [new() { Name = "HR", Area = "holding", ReadLength = 32, Decoder = "raw" }]
}, profiles), "Unknown protocol rejected");
var coils = ConnectionRequestValidator.Validate(new ConnectionRequest
{
    Protocol = "modbus-tcp", Name = "MB07", IpAddress = "192.0.2.26",
    Blocks = [new() { Name = "线圈", Area = "coil", StartAddress = 16, ReadLength = 3, Decoder = "raw" }]
}, profiles);
Equal("coil", coils.Blocks[0].Area, "Modbus coil bit area allows odd byte count");
Console.WriteLine("PASS: Modbus TCP protocol/area/unit validation and shared decoder reuse.");

var tempDirectory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "wcs-profile-checks-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(tempDirectory);
try
{
    string OwnedPath(string fileName)
    {
        var path = Path.GetFullPath(Path.Combine(tempDirectory, fileName));
        if (!string.Equals(Path.GetDirectoryName(path), tempDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Test path escaped the test-owned directory.");
        return path;
    }

    void RejectMutation(Action<JsonObject> mutate, string label)
    {
        var document = JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
        mutate(document);
        var path = Path.Combine(tempDirectory, "invalid.json");
        File.WriteAllText(path, document.ToJsonString());
        Throws<InvalidOperationException>(() => new S7ProfileRegistry(path), label);
    }
    RejectMutation(document => document["version"] = 2, "Future config version");
    RejectMutation(document => document["unknownSetting"] = true, "Unknown config property");
    RejectMutation(document => document["profiles"]![0]!["tags"]![0]!["offset"] = -1, "Negative tag offset");
    RejectMutation(document => document["profiles"]![0]!["tags"]![0]!["dataType"] = "Uint16", "Misspelled data type");
    RejectMutation(document => document["profiles"]![0]!["tags"]![1]!["offset"] = 0, "Overlapping tag byte ranges");
    RejectMutation(document => document["profiles"]![0]!["tags"]![1]!["name"] = "PLC_HEARTBEAT", "Duplicate point name");
    RejectMutation(document => document["profiles"]![0]!["tags"]![28]!["offset"] = 68, "Tag end outside read range");
    RejectMutation(document => document["profiles"]!.AsArray().Add(document["profiles"]![0]!.DeepClone()), "Duplicate profile ID");

    // A new family and altered address must work without touching any C# decoder.
    var customDocument = JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
    customDocument["profiles"]!.AsArray().Add(JsonNode.Parse("""
    {"id":"conveyor","name":"Conveyor","defaultDbNumber":3001,"defaultStartAddress":32,"readLength":8,"defaultPollIntervalMs":1000,
     "tags":[{"name":"STATE","offset":6,"dataType":"UInt16","description":"Status"}]}
    """));
    var customPath = Path.Combine(tempDirectory, "custom.json");
    File.WriteAllText(customPath, customDocument.ToJsonString());
    var customRegistry = new S7ProfileRegistry(customPath);
    var customBytes = new byte[] { 0, 0, 0, 0, 0, 0, 0x12, 0x34 };
    var customTag = customRegistry.Decode("conveyor", customBytes, 32).Single();
    Equal("DBW38", customTag.Address, "Custom profile shifted offset");
    Equal(0x1234u, customTag.Value, "Custom profile decoder");
    var customConnection = ConnectionRequestValidator.Validate(new ConnectionRequest
    {
        Name = "CV01", IpAddress = "192.0.2.11", ProfileId = "conveyor"
    }, customRegistry);
    Equal(3001, customConnection.Blocks[0].DbNumber, "Custom provisioning DB");
    Equal(32, customConnection.Blocks[0].StartAddress, "Custom provisioning base address");

    customDocument["profiles"]!.AsArray().Add(JsonNode.Parse("""
    {"id":"string-sample","name":"String sample","defaultDbNumber":600,"defaultStartAddress":32,"readLength":14,"defaultPollIntervalMs":500,
     "tags":[{"name":"STATE","offset":0,"dataType":"UInt16"},{"name":"TRAY","offset":2,"dataType":"String","length":10}]}
    """));
    var stringProfilePath = Path.Combine(tempDirectory, "string-profile.json");
    File.WriteAllText(stringProfilePath, customDocument.ToJsonString());
    var stringProfiles = new S7ProfileRegistry(stringProfilePath);
    var mixedBytes = new byte[14];
    mixedBytes[1] = 2;
    stringBytes.CopyTo(mixedBytes, 2);
    var mixedTags = stringProfiles.Decode("string-sample", mixedBytes, 32).ToDictionary(tag => tag.Name);
    Equal(2u, mixedTags["STATE"].Value, "Mixed profile keeps numeric values as UInt32");
    Equal("0000123456", mixedTags["TRAY"].Value, "Mixed String profile preserves leading zeroes");
    Equal("DBB34", mixedTags["TRAY"].Address, "String byte address includes the two-byte header");
    Equal(10, mixedTags["TRAY"].Length, "String tag exposes character capacity");
    mixedBytes[3] = 11;
    Throws<ArgumentException>(() => stringProfiles.Decode("string-sample", mixedBytes, 32), "Malformed String invalidates the whole mixed block");
    foreach (var invalidCapacity in new int?[] { null, 0, 255 })
    {
        customDocument["profiles"]!.AsArray().Last()!["tags"]![1]!["length"] = invalidCapacity;
        File.WriteAllText(stringProfilePath, customDocument.ToJsonString());
        Throws<InvalidOperationException>(() => new S7ProfileRegistry(stringProfilePath), "String profile rejects missing/invalid capacity");
    }
    customDocument["profiles"]!.AsArray().Last()!["tags"]![1]!["length"] = 11;
    File.WriteAllText(stringProfilePath, customDocument.ToJsonString());
    Throws<InvalidOperationException>(() => new S7ProfileRegistry(stringProfilePath), "String profile rejects capacity beyond the block boundary");
    Console.WriteLine("PASS: S7 String header/capacity/ASCII validation, mixed numeric decoding, shifted byte addresses and leading-zero preservation.");

    var storePath = OwnedPath("connections.json");
    var store = new ConnectionConfigStore(storePath, profiles);
    Equal(0, store.Load().Count, "Missing store starts empty");
    var savedDevice = quick with { Id = "plc-storage-check", Enabled = false };
    store.Save([savedDevice]);
    var savedJson = File.ReadAllText(storePath);
    var savedDocument = JsonNode.Parse(savedJson)!;
    Equal(2, savedDocument["version"]!.GetValue<int>(), "Saved schema version");
    var reloaded = store.Load().Single();
    Equal(savedDevice.Id, reloaded.Id, "V2 ID round trip");
    Equal(savedDevice.IpAddress, reloaded.IpAddress, "V2 endpoint round trip");
    Equal(false, reloaded.Enabled, "V2 enabled round trip");
    Equal(savedDevice.Blocks[0].Id, reloaded.Blocks[0].Id, "V2 block ID round trip");
    Equal(70, reloaded.Blocks[0].ReadLength, "V2 read length round trip");
    Equal("s7", reloaded.Protocol, "V2 store defaults to S7 protocol");
    Equal("db", reloaded.Blocks[0].Area, "V2 store defaults to db area");

    store.Save([savedDevice, modbus with { Id = "plc-modbus-check" }]);
    var reloadedModbus = store.Load().Single(item => item.Id == "plc-modbus-check");
    Equal("modbus-tcp", reloadedModbus.Protocol, "Modbus protocol round trip");
    Equal(3, reloadedModbus.UnitId, "Modbus unit id round trip");
    Equal("holding", reloadedModbus.Blocks[0].Area, "Modbus area round trip");
    Equal(502, reloadedModbus.Port, "Modbus port round trip");
    store.Save([savedDevice]);

    void RejectStore<T>(Action<JsonObject> mutate, string label) where T : Exception
    {
        var document = JsonNode.Parse(savedJson)!.AsObject();
        mutate(document);
        var json = document.ToJsonString();
        File.WriteAllText(storePath, json);
        Throws<T>(() => store.Load(), label);
        Equal(json, File.ReadAllText(storePath), label + " must preserve source bytes");
    }
    RejectStore<InvalidDataException>(document => document["version"] = 9, "Unknown store version");
    RejectStore<InvalidDataException>(document => document["devices"] = null, "Null store devices");
    RejectStore<InvalidDataException>(document => document["devices"]!.AsArray().Add(document["devices"]![0]!.DeepClone()), "Duplicate device ID");
    RejectStore<InvalidDataException>(document =>
    {
        var duplicate = document["devices"]![0]!.DeepClone();
        duplicate["id"] = "plc-another-id";
        document["devices"]!.AsArray().Add(duplicate);
    }, "Duplicate network endpoint");
    RejectStore<ArgumentException>(document => document["devices"]![0]!["blocks"]![0]!["readLength"] = 69, "Incomplete persisted TC block");
    const string corruptJson = "{\"version\":2,\"devices\":[";
    File.WriteAllText(storePath, corruptJson);
    Throws<JsonException>(() => store.Load(), "Corrupt store must fail loading");
    Equal(corruptJson, File.ReadAllText(storePath), "Corrupt store source preservation");

    var legacyPath = OwnedPath("legacy.json");
    var legacyStore = new ConnectionConfigStore(legacyPath, profiles);
    var legacy = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "tests", "fixtures", "legacy-connections.json")))!.AsArray();
    legacy[0]!["enabled"] = false;
    File.WriteAllText(legacyPath, legacy.ToJsonString());
    var migrated = legacyStore.Load().Single();
    Equal("plc-legacy-migration", migrated.Id, "Legacy device ID retained");
    Equal(false, migrated.Enabled, "Legacy disconnected state retained");
    Equal("tc", migrated.Blocks.Single().Decoder, "Legacy TC profile recognition");
    var migratedId = migrated.Blocks[0].Id;
    var migratedJson = JsonNode.Parse(File.ReadAllText(legacyPath))!;
    Equal(2, migratedJson["version"]!.GetValue<int>(), "Legacy migration persists V2");
    Equal(migratedId, legacyStore.Load().Single().Blocks[0].Id, "Migration block IDs stabilize after first load");

    // Failed migration must not rewrite its original source into a partial V2 file.
    var duplicateLegacy = legacy[0]!.DeepClone();
    duplicateLegacy["id"] = "legacy-duplicate-endpoint";
    legacy.Add(duplicateLegacy);
    var invalidLegacyJson = legacy.ToJsonString();
    File.WriteAllText(legacyPath, invalidLegacyJson);
    Throws<InvalidDataException>(() => legacyStore.Load(), "Invalid legacy migration rejects duplicate endpoint");
    Equal(invalidLegacyJson, File.ReadAllText(legacyPath), "Failed migration preserves original JSON");

    store.Save([savedDevice]);
    var beforeFailedSave = File.ReadAllText(storePath);
    Throws<IOException>(() => store.Save(FailingConfigs(savedDevice)), "Failed enumeration during save");
    Equal(beforeFailedSave, File.ReadAllText(storePath), "Failed save preserves previous target");
    Equal(false, File.Exists(OwnedPath("connections.json.tmp")), "Failed save removes temporary file");
    if (OperatingSystem.IsWindows())
    {
        // Disallow replacement while still allowing reads, forcing failure at the final commit.
        using (var lockedTarget = new FileStream(storePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ThrowsStorage(() => store.Save([savedDevice with { Name = "Must not be committed" }]), "Locked target final rename failure");
            Equal(beforeFailedSave, File.ReadAllText(storePath), "Failed final rename preserves previous target");
        }
        Equal(false, File.Exists(OwnedPath("connections.json.tmp")), "Failed rename removes temporary file");
    }
    Console.WriteLine("PASS: V2 persistence, legacy migration, duplicate/invalid/corrupt rejection, original-file preservation and atomic-save failure recovery.");

    // 集成互联:请求校验、默认端口、密码脱敏与存储往返。
    var mysql = IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "WCS 业务库", Type = "MySQL", Host = "192.0.2.30",
        Database = "wcs", Username = "wcs_app", Password = "secret"
    }, "it-check-1");
    Equal("mysql", mysql.Type, "Integration type normalized");
    Equal(3306, mysql.Port, "MySQL default port");
    Equal(1521, IntegrationTypes.DefaultPort("oracle"), "Oracle default port");
    Equal(6379, IntegrationTypes.DefaultPort("redis"), "Redis default port");
    Equal(true, IntegrationTypes.RequiresDatabase("sqlserver"), "SQL Server needs database");
    Equal(false, IntegrationTypes.RequiresDatabase("redis"), "Redis database optional");
    Equal(true, IntegrationTypes.SupportsCatalog("mysql"), "MySQL supports database catalog");
    Equal(true, IntegrationTypes.SupportsCatalog("oracle"), "Oracle supports service catalog");
    Equal(false, IntegrationTypes.SupportsCatalog("redis"), "Redis has no catalog");
    // 数据库清单探测:允许空数据库名(连实例枚举)、拒绝 Redis/非法主机/缺用户名、密码可保留。
    var catalogProbe = IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "mysql", Host = "192.0.2.30", Username = "root", Password = "pwd"
    });
    Equal("", catalogProbe.Database, "Catalog probe does not require a database name");
    Equal("mysql", catalogProbe.Type, "Catalog probe keeps type");
    Equal(3306, catalogProbe.Port, "Catalog probe uses default port");
    var catalogKeep = IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "mysql", Host = "192.0.2.30", Username = "wcs_app"
    }, mysql);
    Equal("secret", catalogKeep.Password, "Catalog probe keeps stored password");
    Throws<ArgumentException>(() => IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "redis", Host = "192.0.2.32", Username = "u"
    }), "Redis catalog rejected");
    Throws<ArgumentException>(() => IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "mysql", Host = "bad host!", Username = "u"
    }), "Catalog host pattern rejects spaces");
    Throws<ArgumentException>(() => IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "mysql", Host = "192.0.2.30"
    }), "Catalog requires username");
    Throws<ArgumentException>(() => IntegrationRequestValidator.ValidateCatalog(new IntegrationRequest
    {
        Type = "oracle", Host = "192.0.2.33", Username = "system"
    }), "Oracle catalog needs a connectable service name");
    var summary = IntegrationSummary.From(mysql);
    Equal(true, summary.HasPassword, "Summary exposes password presence only");
    Equal("MySQL", summary.TypeLabel, "Summary type label");

    var keepPassword = IntegrationRequestValidator.ValidateUpdate(new IntegrationRequest
    {
        Name = "WCS 业务库", Type = "mysql", Host = "192.0.2.30", Database = "wcs", Username = "wcs_app"
    }, mysql);
    Equal("secret", keepPassword.Password, "Blank update keeps stored password");
    Throws<ArgumentException>(() => IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "X", Type = "db2", Host = "h"
    }, "x"), "Unknown integration type");
    Throws<ArgumentException>(() => IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "X", Type = "mysql", Host = "192.0.2.31", Username = "u"
    }, "x"), "MySQL requires database");
    Throws<ArgumentException>(() => IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "X", Type = "mysql", Host = "192.0.2.31", Database = "d"
    }, "x"), "MySQL requires username");
    Throws<ArgumentException>(() => IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "X", Type = "redis", Host = "192.0.2.32", Database = "16"
    }, "x"), "Redis logical db range");
    Throws<ArgumentException>(() => IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "X", Type = "redis", Host = "bad host!", Port = 6379
    }, "x"), "Host pattern rejects spaces");
    var redisDraft = IntegrationRequestValidator.Validate(new IntegrationRequest
    {
        Name = "缓存", Type = "redis", Host = "192.0.2.32", Database = "2"
    }, "it-check-2");
    Equal(6379, redisDraft.Port, "Redis default port");
    Equal("2", redisDraft.Database, "Redis logical db kept");

    var integrationPath = OwnedPath("integrations.json");
    var integrationStore = new IntegrationConfigStore(integrationPath);
    Equal(0, integrationStore.List().Count, "Missing integration store starts empty");
    integrationStore.Add(mysql);
    Throws<ArgumentException>(() => integrationStore.Add(mysql), "Duplicate integration id rejected");
    var updated = integrationStore.Update(mysql.Id, current => current with { Enabled = false, Password = "rotated" });
    Equal(false, updated!.Enabled, "Integration update round trip");
    Equal("rotated", integrationStore.Find(mysql.Id)!.Password, "Password rotation persisted");
    Equal(true, integrationStore.Remove(mysql.Id), "Integration remove");
    Equal(false, integrationStore.Remove(mysql.Id), "Integration remove missing");
    var persistedDocument = JsonNode.Parse(File.ReadAllText(integrationPath))!;
    Equal(1, persistedDocument["version"]!.GetValue<int>(), "Integration store schema version");
    var corruptIntegration = "{\"version\":9,\"integrations\":[";
    File.WriteAllText(integrationPath, corruptIntegration);
    // 新实例绕过内存缓存,验证损坏文件在加载时直接失败且不改写源文件。
    Throws<JsonException>(() => new IntegrationConfigStore(integrationPath).List(), "Corrupt integration store must fail loading");
    Equal(corruptIntegration, File.ReadAllText(integrationPath), "Corrupt integration store source preservation");
    Console.WriteLine("PASS: Integration validation, defaults, password keep/masking contract and store round trip.");

    // 项目建模:楼层/库区校验、JSON 往返、引用完整性。
    var siteModel = ProjectModelValidator.Validate(new ProjectModelRequest
    {
        Floors = [new() { Level = -1, Name = "地下一层" }, new() { Level = 1, Name = "一层" }, new() { Level = 2, Name = "二层" }],
        Zones =
        [
            new() { Key = "A-Zone", Name = "A 库区", Floors = [1, 2], Description = "巷道 1-5" },
            new() { Key = "b-zone", Name = "B 库区", Floors = [-1] }
        ]
    });
    Equal(3, siteModel.Floors.Count, "Model floors kept");
    Equal(-1, siteModel.Floors[0].Level, "Floors sorted by level");
    Equal("a-zone", siteModel.Zones[0].Key, "Zone key normalized lowercase");
    Equal(2, siteModel.Zones.Count, "Model zones kept");
    var modelRoundTrip = ProjectModelValidator.Parse(ProjectModelValidator.ToJson(siteModel).ToJsonString());
    Equal("巷道 1-5", modelRoundTrip.Zones.Single(zone => zone.Key == "a-zone").Description, "Model JSON round trip");
    Throws<ArgumentException>(() => ProjectModelValidator.Validate(new ProjectModelRequest { Floors = [] }), "Model requires floors");
    Throws<ArgumentException>(() => ProjectModelValidator.Validate(new ProjectModelRequest
    {
        Floors = [new() { Level = 1, Name = "一层" }, new() { Level = 1, Name = "又一层" }]
    }), "Duplicate floor level");
    Throws<ArgumentException>(() => ProjectModelValidator.Validate(new ProjectModelRequest
    {
        Floors = [new() { Level = 1, Name = "一层" }],
        Zones = [new() { Key = "z1", Name = "Z", Floors = [2] }]
    }), "Zone must reference defined floors");
    Throws<ArgumentException>(() => ProjectModelValidator.Validate(new ProjectModelRequest
    {
        Floors = [new() { Level = 1, Name = "一层" }],
        Zones = [new() { Key = "bad key", Name = "Z", Floors = [1] }]
    }), "Zone key pattern");
    Throws<ArgumentException>(() => ProjectModelValidator.Validate(new ProjectModelRequest
    {
        Floors = [new() { Level = 1, Name = "一层" }],
        Zones = [new() { Key = "z1", Name = "Z", Floors = [] }]
    }), "Zone requires at least one floor");
    Equal(0, ProjectModelValidator.Parse(null).Floors.Count, "Missing model row falls back to empty");
    Console.WriteLine("PASS: Project model floor/zone validation, reference integrity and JSON round trip.");

    // CAD 图纸:文件名消毒、重名去重、索引往返、删除对账。
    Equal("drawing.dwg", CadFileStore.SanitizeFileName("一层平面.dwg"), "CJK stem collapses to fallback");
    Equal("1F-Layout.dxf", CadFileStore.SanitizeFileName("1F Layout.DXF"), "Extension normalized lowercase");
    Equal("report.v2.pdf", CadFileStore.SanitizeFileName("report.v2.pdf"), "Dots preserved");
    var cadOptions = new GatewayOptions { ConfigFile = Path.Combine(tempDirectory, "connections.json") };
    var cadStore = new CadFileStore(cadOptions, tempDirectory);
    Equal(0, cadStore.List("default").Count, "CAD list starts empty");
    var firstCad = await cadStore.AddAsync("default", "一层平面.dwg",
        new MemoryStream([1, 2, 3, 4]), "checker", CancellationToken.None);
    Equal("drawing.dwg", firstCad.File, "CAD physical name sanitized");
    Equal("一层平面.dwg", firstCad.DisplayName, "CAD display name original");
    var secondCad = await cadStore.AddAsync("default", "二层平面.dwg",
        new MemoryStream([5, 6]), "checker", CancellationToken.None);
    Equal("drawing-2.dwg", secondCad.File, "CAD name conflict de-duplicated");
    Equal(2, cadStore.List("default").Count, "CAD index round trip");
    await AssertThrowsAsync<ArgumentException>(async () =>
        await cadStore.AddAsync("default", "evil.exe", new MemoryStream([1]), "checker", CancellationToken.None),
        "CAD extension whitelist");
    await AssertThrowsAsync<ArgumentException>(async () =>
        await cadStore.AddAsync("default", "empty.pdf", Stream.Null, "checker", CancellationToken.None),
        "CAD empty file rejected");
    Equal(true, cadStore.Remove("default", firstCad.File), "CAD remove");
    Equal(false, cadStore.Remove("default", firstCad.File), "CAD remove missing");
    Equal(1, cadStore.List("default").Count, "CAD index after remove");
    // CAD 测试目录是测试私有子树,用完即清;外层 finally 只处理根目录文件。
    Directory.Delete(Path.Combine(tempDirectory, "projects"), recursive: true);
    Console.WriteLine("PASS: CAD filename sanitizing, conflict de-dup, whitelist/empty rejection and index round trip.");

    // 功能点注册表:All/Defaults 从 Catalog 派生,锁定约束由注册表声明。
    Equal(ProjectFeatures.Catalog.Count, ProjectFeatures.All.Length, "Feature keys derive from catalog");
    Equal(ProjectFeatures.Catalog.Count, ProjectFeatures.Defaults.Count, "Feature defaults derive from catalog");
    Equal(true, ProjectFeatures.Catalog.Single(item => item.Key == ProjectFeatures.Twin).Locked,
        "Twin feature locked by catalog");
    Equal(PlatformPermissions.ManageConnections,
        ProjectFeatures.Catalog.Single(item => item.Key == ProjectFeatures.Devices).Permission,
        "Feature page permission from catalog");

    // 模板清单的建模/主题默认值:合法则加载,非法在启动期直接拒绝。
    string WriteTemplate(string code, string modelJson, string? themeJson = null)
    {
        var directory = Path.Combine(tempDirectory, "webroot", "templates", code);
        Directory.CreateDirectory(directory);
        var theme = themeJson is null ? "" : $",\"theme\":{themeJson}";
        File.WriteAllText(Path.Combine(directory, "manifest.json"),
            $$"""{"code":"{{code}}","name":"模板 {{code}}","version":"1.0.0","model":{{modelJson}}{{theme}}}""");
        return Path.Combine(tempDirectory, "webroot");
    }

    var webRoot = WriteTemplate("tpl-model",
        """{"floors":[{"level":1,"name":"一层"}],"zones":[{"key":"z-main","name":"主库区","floors":[1]}]}""",
        """{"title":"演示仓"}""");
    var templateStore = new TemplateStore(webRoot);
    var templateManifest = templateStore.Get("tpl-model")!;
    Equal(1, templateManifest.Model!.Floors!.Count, "Template model loaded");
    Equal("演示仓", templateManifest.Theme!["title"]!.GetValue<string>(), "Template theme loaded");
    WriteTemplate("tpl-bad-model",
        """{"floors":[{"level":1,"name":"一层"}],"zones":[{"key":"z-bad","name":"B","floors":[9]}]}""");
    Throws<InvalidOperationException>(() => new TemplateStore(webRoot), "Template model reference rejected");
    WriteTemplate("tpl-bad-model",
        """{"floors":[{"level":1,"name":"一层"}]}""",
        $$"""{"title":"{{new string('x', 4100)}}"}""");
    Throws<InvalidOperationException>(() => new TemplateStore(webRoot), "Template theme size rejected");
    Directory.Delete(Path.Combine(tempDirectory, "webroot"), recursive: true);
    Console.WriteLine("PASS: Feature catalog single-source metadata and template model/theme validation.");

    // 导航注册表:页面集合装配分组,顺序稳定,落地页不单独成组,未知页面有兜底分组。
    var navPages = new List<ProjectPage>
    {
        new(ProjectFeatures.Twin, "三维现场", "/p/demo"),
        new(ProjectFeatures.Devices, "设备连接", "/p/demo/devices"),
        new(ProjectFeatures.Simulator, "模拟 PLC", "/p/demo/simulator"),
        new("integrations", "集成互联", "/p/demo/integrations"),
        new("admin", "项目管理", "/p/demo/admin"),
        new("x:Overview", "项目概览", "/p/demo/x/Overview", Custom: true)
    };
    var navGroups = ProjectNavigation.Build(navPages);
    Equal(4, navGroups.Count, "Navigation groups assembled");
    Equal("connections", navGroups[0].Key, "Navigation order: connections first");
    Equal(2, navGroups[0].Items.Count, "Connections group keeps both pages");
    Equal("真实 PLC", navGroups[0].Items[0].Title, "Navigation item title from registry");
    Equal("模拟 PLC", navGroups[0].Items[1].Title, "Navigation item order inside group");
    Equal("custom", navGroups[3].Key, "Custom pages group last");
    Equal("项目定制", navGroups[3].Items[0].Description, "Custom page description");
    Equal("", navGroups[3].Items[0].Short, "Custom page summary has no short label");
    Equal(0, ProjectNavigation.Build([new(ProjectFeatures.Twin, "三维现场", "/p/demo")]).Count,
        "Landing page does not create a nav group");
    var unknownGroup = ProjectNavigation.Build([new("report", "报表", "/p/demo/report")]).Single();
    Equal("more", unknownGroup.Key, "Unregistered page falls back to more group");
    Equal("/p/demo/report", unknownGroup.Items.Single().Path, "Unknown page keeps its path");
    Console.WriteLine("PASS: Navigation registry grouping, ordering, empty-group and unknown-page fallback.");
}
finally
{
    var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
    if (!string.Equals(Path.GetDirectoryName(tempDirectory)?.TrimEnd(Path.DirectorySeparatorChar),
        temporaryRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
        !Path.GetFileName(tempDirectory).StartsWith("wcs-profile-checks-", StringComparison.Ordinal))
        throw new InvalidOperationException("Refusing to clean an unexpected test directory.");
    // Enumerate and verify immediate task-owned files; never perform a recursive delete.
    foreach (var path in Directory.GetFiles(tempDirectory))
    {
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath), tempDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to clean a file outside the test directory.");
        File.Delete(fullPath);
    }
    Directory.Delete(tempDirectory);
}

Console.WriteLine("PASS: TC 29-point decoding, endianness, UInt32 range, reserved gap, shifted addresses, strict validation and custom profiles.");

RunModelingContractChecks(root);
Console.WriteLine("PASS: SceneDocument/坐标/身份契约校验、逆变换与控制点报告。");

static void RunModelingContractChecks(string root)
{
    var fixtures = Path.Combine(root, "tests", "fixtures", "modeling");
    JsonNode Load(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, name)))!;

    var valid = SceneDocumentValidator.Validate(Load("scene-valid.json"), "default");
    Equal("pass", valid.Report.Status, "Valid scene document passes");
    Equal(4, valid.Document!.Objects.Count, "Valid scene keeps all objects");
    Equal(2, valid.Document.Floors.Count, "Valid scene floors");
    Equal("*", valid.Document.Objects.Single(item => item.Kind == "crane").Floor, "Cross-floor crane keeps * floor");
    Equal("default:1:conveyor:1028", valid.Document.Objects[0].Id, "Identity format preserved");
    Equal("legacy-layout", valid.Document.Source!.Kind, "Source kind parsed");

    var duplicate = SceneDocumentValidator.Validate(Load("scene-invalid-duplicate.json"), "default");
    Equal("fail", duplicate.Report.Status, "Duplicate scene rejected");
    True(duplicate.Document is null, "Rejected scene must not produce a document");
    True(duplicate.Report.Issues.Any(issue => issue.Code == "SCENE_DUPLICATE"), "Duplicate ID reported");
    True(duplicate.Report.Issues.Any(issue => issue.Code == "SCENE_CROSS_FLOOR_DUPLICATE"),
        "Cross-floor crane instantiated twice reported");

    var identity = SceneDocumentValidator.Validate(Load("scene-invalid-identity.json"), "default");
    Equal("fail", identity.Report.Status, "Identity violations rejected");
    True(identity.Report.Issues.Any(issue => issue.Code == "SCENE_OBJECT_ID"), "Malformed stable ID reported");
    True(identity.Report.Issues.Any(issue => issue.Code == "SCENE_OBJECT_FLOOR"), "Floor/ID mismatch reported");
    True(identity.Report.Issues.Any(issue => issue.Code == "SCENE_OBJECT_TEMPLATE"), "Template version format reported");
    True(identity.Report.Issues.Any(issue => issue.Code == "SCENE_SIZE"), "Non-positive size reported");

    var crs = SceneDocumentValidator.Validate(Load("scene-invalid-crs.json"), "default");
    Equal("fail", crs.Report.Status, "Invalid CRS rejected");
    True(crs.Report.Issues.Any(issue => issue.Code == "SCENE_CRS"), "Unsupported cad unit reported");
    True(crs.Report.Issues.Any(issue => issue.Code == "SCENE_FLOORS"), "Empty floor list reported");

    var mismatch = SceneDocumentValidator.Validate(Load("scene-valid.json"), "demo");
    Equal("fail", mismatch.Report.Status, "Cross-project document rejected");
    True(mismatch.Report.Issues.Any(issue => issue.Code == "SCENE_PROJECT_MISMATCH"), "Project mismatch reported");

    // 坐标契约：CAD(mm) → 世界(m)，含 90° yaw、平移与楼层标高，逆变换必须回到原点。
    var system = SceneCoordinates.CreateCrs("mm", 0.001, 90, new ScenePoint(10, 0, -4), 10);
    var world = SceneCoordinates.CadToWorld(new ScenePoint(1000, 2000, 500), system);
    Equal(10 - 2.0, Math.Round(world.X, 6), "90° yaw maps CAD +Y to world -X");
    Equal(10.5, Math.Round(world.Y, 6), "Floor elevation and CAD Z both apply");
    Equal(-5.0, Math.Round(world.Z, 6), "90° yaw maps CAD +X to world -Z");
    var back = SceneCoordinates.WorldToCad(world, system);
    Equal(1000.0, Math.Round(back.X, 6), "Inverse transform recovers CAD X");
    Equal(2000.0, Math.Round(back.Y, 6), "Inverse transform recovers CAD Y");
    Equal(500.0, Math.Round(back.Z, 6), "Inverse transform recovers CAD Z");

    var quaternion = SceneCoordinates.YawQuaternion(90);
    Equal(0.0, Math.Round(quaternion.X, 6), "Yaw quaternion x");
    Equal(Math.Round(Math.Sqrt(0.5), 6), Math.Round(quaternion.Y, 6), "Yaw quaternion y (three.js order)");
    Equal(0.0, Math.Round(quaternion.Z, 6), "Yaw quaternion z");
    Equal(Math.Round(Math.Sqrt(0.5), 6), Math.Round(quaternion.W, 6), "Yaw quaternion w");

    // 控制点：3mm 内通过，10mm 失败，无控制点必须是 unverified 而不是 pass。
    var identityCrs = SceneCoordinates.CreateCrs();
    var passing = SceneCoordinates.CheckControlPoints(
        [new ControlPointPair("A", new ScenePoint(0, 0, 0), new ScenePoint(0.003, 0, 0))], identityCrs);
    Equal("pass", passing.Status, "Deviation within tolerance passes");
    Equal(0.003, Math.Round(passing.MaxDeviation, 6), "Max deviation reported");
    var failing = SceneCoordinates.CheckControlPoints(
        [new ControlPointPair("A", new ScenePoint(0, 0, 0), new ScenePoint(0.01, 0, 0))], identityCrs);
    Equal("fail", failing.Status, "Deviation over tolerance fails");
    Equal("unverified", SceneCoordinates.CheckControlPoints([], identityCrs).Status,
        "No control points is unverified");

    // 身份规则：跨层机构不带楼层，来源编号规范化后大小写无关，重复审计必须能发现。
    Equal("default:*:crane:TC01", ObjectIdentity.CrossFloorId("default", "crane", "tc01"),
        "Cross-floor crane ID normalizes source");
    Equal("default:1:conveyor:1028", ObjectIdentity.Build("default", 1, "conveyor", " 1028 "),
        "Identity built from drawing number");
    Equal("1", ObjectIdentity.Require("default:1:conveyor:1028").Floor, "Identity parsed");
    True(ObjectIdentity.Parse("default:1:robot:1028") is null, "Unknown kind rejected");
    True(ObjectIdentity.Parse("default:1:conveyor") is null, "Incomplete identity rejected");
    var audit = ObjectIdentity.Audit(valid.Document.Objects
        .Append(valid.Document.Objects[0]).ToList());
    True(!audit.Ok && audit.Duplicates.Count == 1, "Identity audit detects duplicates");

    // 等价场景（由旧布局导出）必须能通过同一份校验器：这是新数据链路驱动旧场景的前提。
    var equivalencePath = Path.Combine(root, "templates", "asrs-standard", "scene.json");
    True(File.Exists(equivalencePath), "Equivalence scene document exists");
    var equivalence = SceneDocumentValidator.Validate(
        JsonNode.Parse(File.ReadAllText(equivalencePath))!, "default");
    Equal("pass", equivalence.Report.Status, "Equivalence scene document passes validation");
    Equal(159, equivalence.Document!.Objects.Count, "Equivalence scene object count");
    Equal(152, equivalence.Document.Objects.Count(item => item.Kind == "conveyor"), "Conveyor count matches drawing");
    Equal(5, equivalence.Document.Objects.Count(item => item.Kind == "crane"), "Five cross-floor cranes only");
    True(equivalence.Document.Objects.Where(item => item.Kind == "crane").All(item => item.Floor == "*"),
        "Cranes are not instantiated per floor");
    Equal(10.0, equivalence.Document.Floors[1].Elevation, "Second floor elevation follows rack height");

    var checkTemplates = new TemplateStore(root);
    var defaultLoaded = TemplateSceneLoader.TryLoad(checkTemplates, "default", "asrs-standard@1", "default");
    True(defaultLoaded is not null, "Template scene loads for default project");
    Equal("pass", SceneDocumentValidator.Validate(defaultLoaded!.Document, "default").Report.Status,
        "Template scene passes validation for default");
    var demoLoaded = TemplateSceneLoader.TryLoad(checkTemplates, "demo", "", "default");
    True(demoLoaded is not null, "Platform layout fallback resolves template scene for demo project");
    var demoValidated = SceneDocumentValidator.Validate(demoLoaded!.Document, "demo");
    Equal("pass", demoValidated.Report.Status, "Template scene rewrites object IDs for target project");
    Equal(152, demoValidated.Document!.Objects.Count(item => item.Kind == "conveyor"),
        "Rewritten template scene retains all 152 conveyors");

    // 空白会被折叠成横线，冒号等分隔符则会让身份歧义，必须直接拒绝。
    Equal("1-028-X", ObjectIdentity.NormalizeSource("1 028 x"), "Whitespace collapses into dashes");
    Throws<ArgumentException>(() => ObjectIdentity.NormalizeSource("10:28"), "Colon rejected in source number");

    RunChangeSetChecks(Load("scene-valid.json"));
}

static void RunChangeSetChecks(JsonNode source)
{
    JsonObject Document() => (JsonObject)source.DeepClone();

    JsonObject ChangeSet(string baseVersion, params (string Field, object? After)[] changes)
    {
        var entries = new JsonArray();
        foreach (var (field, after) in changes)
        {
            entries.Add(new JsonObject
            {
                ["objectId"] = "default:1:rack:RA01",
                ["field"] = field,
                ["after"] = after is null ? null : JsonValue.Create(after)
            });
        }
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["projectCode"] = "default",
            ["changeSetId"] = "cs-check",
            ["baseVersion"] = baseVersion,
            ["idempotencyKey"] = "check-key-0001",
            ["author"] = "checker",
            ["changes"] = entries
        };
    }

    var document = Document();
    var valid = ChangeSetApplier.Apply(document, ChangeSet("draft-1",
        ("size.height", 10.5), ("params.levels", 5), ("yawDeg", 90)), "default");
    True(valid.Ok, "Valid changeset applies");
    Equal(3, valid.Applied, "Applied change count");
    var rack = valid.Document!["objects"]!.AsArray()
        .Select(node => node!.AsObject())
        .First(item => item["id"]!.GetValue<string>() == "default:1:rack:RA01");
    Equal(10.5, rack["size"]!["height"]!.GetValue<double>(), "Size field changed");
    Equal(5, rack["params"]!["levels"]!.GetValue<int>(), "Param field changed");
    Equal(90.0, rack["yawDeg"]!.GetValue<double>(), "Yaw changed");
    // 变更后的文档仍必须通过结构校验（版本号未改，仍是 draft-1）。
    Equal("pass", SceneDocumentValidator.Validate(valid.Document, "default").Report.Status,
        "Changed document still validates");

    var identity = ChangeSetApplier.Apply(document, ChangeSet("draft-1", ("id", "default:1:rack:RA99")), "default");
    True(!identity.Ok && identity.Issues.Any(issue => issue.Code == "CHANGESET_FIELD"),
        "Identity field change rejected");
    var sourceField = ChangeSetApplier.Apply(document, ChangeSet("draft-1", ("source.drawingNo", "X")), "default");
    True(!sourceField.Ok && sourceField.Issues.Any(issue => issue.Code == "CHANGESET_FIELD"),
        "Source field change rejected");

    var stale = ChangeSetApplier.Apply(document, ChangeSet("draft-0", ("yawDeg", 10)), "default");
    True(!stale.Ok && stale.Issues.Any(issue => issue.Code == "CHANGESET_BASE"), "Base version mismatch rejected");

    var missingObject = new JsonObject
    {
        ["schemaVersion"] = 1, ["projectCode"] = "default", ["changeSetId"] = "cs-check",
        ["baseVersion"] = "draft-1", ["idempotencyKey"] = "check-key-0002", ["author"] = "checker",
        ["changes"] = new JsonArray(new JsonObject
        {
            ["objectId"] = "default:1:rack:NOPE", ["field"] = "yawDeg", ["after"] = 1
        })
    };
    var missing = ChangeSetApplier.Apply(document, missingObject, "default");
    True(!missing.Ok && missing.Issues.Any(issue => issue.Code == "CHANGESET_OBJECT_MISSING"),
        "Unknown object rejected");

    var rangeSet = (JsonObject)ChangeSet("draft-1", ("size.height", 40)).DeepClone();
    rangeSet["changes"]![0]!["allowedRange"] = new JsonArray(4, 20);
    var range = ChangeSetApplier.Apply(document, rangeSet, "default");
    True(!range.Ok && range.Issues.Any(issue => issue.Code == "CHANGESET_RANGE"), "Out-of-range value rejected");

    var badType = (JsonObject)ChangeSet("draft-1", ("size.width", "wide")).DeepClone();
    var typeIssue = ChangeSetApplier.Apply(document, badType, "default");
    True(!typeIssue.Ok && typeIssue.Issues.Any(issue => issue.Code == "CHANGESET_VALUE"),
        "Non-numeric size rejected");

    var wrongProject = ChangeSetApplier.Apply(document, ChangeSet("draft-1", ("yawDeg", 0)), "demo");
    True(!wrongProject.Ok && wrongProject.Issues.Any(issue => issue.Code == "CHANGESET_PROJECT"),
        "Cross-project changeset rejected");

    // 应用器不能修改传入的基线文档（不可变版本的前提）。
    Equal("draft-1", document["version"]!.GetValue<string>(), "Base document untouched");
    Equal(10.0, document["objects"]!.AsArray()
        .Select(node => node!.AsObject())
        .First(item => item["id"]!.GetValue<string>() == "default:1:rack:RA01")["size"]!["height"]!.GetValue<double>(),
        "Base document value untouched");
}

static void True(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException($"{label}: expected true.");
}


// AI 提案：供应商中立配置 + JS 补丁门禁（纯本地，不发起任何外部调用）。
var aiOptions = new AiOptions();
Equal("deepseek-flash", aiOptions.Model, "Default model must be a currently available model");
Equal("deepseek-flash", aiOptions.EffectiveVisionModel, "Vision model falls back to text model");
Equal(false, aiOptions.IsLive, "AI stays offline without Enabled + ApiKey");
aiOptions.Validate();
var otherVendor = new AiOptions
{
    Provider = "local-vllm", Endpoint = "http://127.0.0.1:8000/v1/chat/completions",
    ApiKey = "placeholder", Model = "qwen-local", VisionModel = "", SupportsVision = false,
    SupportsJsonMode = false, Enabled = true
};
otherVendor.Validate();
Equal(true, otherVendor.IsLive, "Another OpenAI-compatible vendor becomes live once configured");
Equal(false, otherVendor.SupportsVision, "Provider without vision must be declared explicitly");
Equal("qwen-local", otherVendor.EffectiveVisionModel, "Vision model falls back per vendor");

var script = "(function(){ 'use strict';\n  const layout = { 1: [] };\n  window.WCS_CONVEYOR_LAYOUT = layout;\n}());\n";
var patch = new JsonObject
{
    ["proposalType"] = "js-patch",
    ["targetFile"] = "layout.js",
    ["baseSha256"] = JsPatchValidator.Sha256(script),
    ["replacements"] = new JsonArray(new JsonObject
    {
        ["find"] = "const layout = { 1: [] };",
        ["replace"] = "const layout = { 1: [], 2: [] };",
        ["reason"] = "add 2F"
    })
};
var validatedPatch = JsPatchValidator.Validate(patch, script);
Equal(true, validatedPatch.Content.Contains("2: []"), "Patch applies unique replacement");
Equal(1, validatedPatch.Replacements.Count, "One replacement recorded");

var stale = (JsonObject)patch.DeepClone();
stale["baseSha256"] = "00" + new string('0', 62);
Throws<ArgumentException>(() => JsPatchValidator.Validate(stale, script), "Stale baseline rejected");
var forbidden = (JsonObject)patch.DeepClone();
((JsonObject)forbidden["replacements"]![0]!)["replace"] = "fetch('/api/x');";
Throws<ArgumentException>(() => JsPatchValidator.Validate(forbidden, script), "Network-capable replacement rejected");
var missing = (JsonObject)patch.DeepClone();
((JsonObject)missing["replacements"]![0]!)["find"] = "not in the file";
Throws<ArgumentException>(() => JsPatchValidator.Validate(missing, script), "Missing fragment rejected");
var wrongFile = (JsonObject)patch.DeepClone();
wrongFile["targetFile"] = "twin-scene.js";
Throws<ArgumentException>(() => JsPatchValidator.Validate(wrongFile, script), "Non-whitelisted target rejected");
var removedExport = (JsonObject)patch.DeepClone();
((JsonObject)removedExport["replacements"]![0]!)["find"] = "window.WCS_CONVEYOR_LAYOUT = layout;";
((JsonObject)removedExport["replacements"]![0]!)["replace"] = "globalThis.OTHER = layout;";
Throws<ArgumentException>(() => JsPatchValidator.Validate(removedExport, script), "Removing global export rejected");
// 按项目 AI 配置：脱敏、字段级覆盖、Key 三态、capabilities 不回显密钥（纯本地临时目录）。
var configRoot = Path.Combine(Path.GetTempPath(), "wcs-ai-config-" + Guid.NewGuid().ToString("N"));
var configStore = new AiProjectConfigStore(configRoot, new AiOptions());
const string secret = "sk-test-abcdef1234";
Equal("sk-****1234", AiProjectConfigStore.MaskApiKey(secret), "Key masked with prefix and tail");
Equal("", AiProjectConfigStore.MaskApiKey(""), "Empty key has no mask");
Equal("****", AiProjectConfigStore.MaskApiKey("short"), "Very short key fully hidden");

var saved = configStore.SaveAsync("default", new AiProjectConfigRequest
{
    Provider = "deepseek", Endpoint = "https://api.deepseek.com/chat/completions",
    Model = "deepseek-flash", ApiKey = secret, SupportsVision = true, Enabled = true
}).GetAwaiter().GetResult();
Equal(secret, saved.ApiKey, "Key is stored server-side only");
var responseJson = JsonSerializer.Serialize(configStore.ToResponse("default", saved));
True(!responseJson.Contains(secret), "Config response must never echo the raw key");
True(responseJson.Contains("sk-****1234"), "Config response returns masked key");
True(responseJson.Contains("hasApiKey"), "Config response declares key presence");

var merged = AiProjectConfigStore.Merge(new AiOptions(), saved);
Equal(true, merged.IsLive, "Project key enables the live provider");
Equal("deepseek-flash", merged.Model, "Project model overrides default");
Equal("https://api.deepseek.com/chat/completions", merged.Endpoint, "Project endpoint overrides default");
var capsJson = JsonSerializer.Serialize(AiProjectConfigStore.Capabilities(merged));
True(!capsJson.Contains(secret) && !capsJson.Contains("ApiKey"), "capabilities.ai must not carry any key");
True(capsJson.Contains("supportsJsPatch"), "capabilities.ai declares JS patch support");

var untouched = configStore.SaveAsync("default", new AiProjectConfigRequest { Model = "qwen-local" })
    .GetAwaiter().GetResult();
Equal(secret, untouched.ApiKey, "Leaving apiKey blank keeps the stored key");
Equal("qwen-local", untouched.Model, "Only the provided field changes");
var cleared = configStore.SaveAsync("default", new AiProjectConfigRequest { ClearApiKey = true })
    .GetAwaiter().GetResult();
Equal("", cleared.ApiKey, "ClearApiKey removes the stored key");
Throws<ArgumentException>(() => configStore.SaveAsync("default", new AiProjectConfigRequest
{
    Endpoint = "not-a-url"
}).GetAwaiter().GetResult(), "Invalid endpoint is rejected");
var clone = merged.Clone();
clone.Model = "changed";
Equal("deepseek-flash", merged.Model, "Clone does not mutate the resolved options");
Directory.Delete(configRoot, true);

// 离线问答：只依据统计字段，不编造数量。
var askContext = new JsonObject
{
    ["scene"] = new JsonObject { ["version"] = "draft-7" },
    ["objects"] = new JsonObject
    {
        ["total"] = 159,
        ["byKind"] = new JsonObject { ["conveyor"] = 152, ["rack"] = 2, ["crane"] = 5 },
        ["byFloor"] = new JsonObject { ["1"] = 96, ["2"] = 56, ["*"] = 5 },
        ["crossFloor"] = 5,
        ["bound"] = 12
    },
    ["photos"] = new JsonObject { ["assets"] = 3, ["calibrations"] = 1 }
};
var craneAnswer = AiAskService.OfflineAnswer("本项目有多少台堆垛机设备？", askContext);
True(craneAnswer.Contains("5 台堆垛机"), "Offline answer reads crane count from context");
True(craneAnswer.Contains("objects.byKind.crane"), "Offline answer cites the statistic field");
var totalAnswer = AiAskService.OfflineAnswer("一共有多少个对象", askContext);
True(totalAnswer.Contains("159 个"), "Offline total comes from context");
var unknownAnswer = AiAskService.OfflineAnswer("现场今天温度多少？", askContext);
True(unknownAnswer.Contains("离线启发式"), "Unanswerable offline question states the boundary");

// 试连草稿：未保存的 Key 叠加到已保存配置上立即可测，且绝不落盘。
var draftRoot = Path.Combine(Path.GetTempPath(), "wcs-ai-draft-" + Guid.NewGuid().ToString("N"));
var draftFactory = new AiProviderFactory(new AiOptions(),
    new AiProjectConfigStore(draftRoot, new AiOptions()), new StubHttpClientFactory(), NullLoggerFactory.Instance);
True(!AiProjectConfigStore.HasOverrides(null), "Empty test body means: use the saved config");
True(AiProjectConfigStore.HasOverrides(new AiProjectConfigRequest { ApiKey = "sk-x" }), "Draft with a key counts as override");
var draftRuntime = draftFactory.ResolveDraftAsync("default", new AiProjectConfigRequest
{
    Endpoint = "https://api.deepseek.com/chat/completions", Model = "deepseek-flash",
    ApiKey = "sk-draft-1234567890", Enabled = true
}).GetAwaiter().GetResult();
Equal(true, draftRuntime.Options.IsLive, "Unsaved key is enough to test connectivity");
True(draftRuntime.Chat is not null, "Draft runtime exposes the real chat channel");
True(!File.Exists(Path.Combine(draftRoot, "default", "ai-config.json")), "Draft test must not persist anything");
var offlineDraft = draftFactory.ResolveDraftAsync("default", new AiProjectConfigRequest { Model = "deepseek-flash" })
    .GetAwaiter().GetResult();
Equal(false, offlineDraft.Options.IsLive, "Draft without any key stays offline");
var unenabledWithKey = new AiOptions { Enabled = false, ApiKey = "sk-draft-1234567890", Endpoint = "https://api.deepseek.com/chat/completions" };
True(draftFactory.CreateChatClient(unenabledWithKey) is not null, "Connectivity test can create chat client whenever a key is present");
Throws<ArgumentException>(() => new AiOptions { Enabled = true, ApiKey = "sk-x", Endpoint = "" }.Validate(),
    "Live AI configuration requires non-empty endpoint");
if (Directory.Exists(draftRoot)) Directory.Delete(draftRoot, true);
Equal(7, AiVendors.All.Count, "Vendor catalog lists six mainstream vendors plus custom");
True(AiVendors.All.All(vendor => vendor.Id is "custom" || vendor.Endpoint.StartsWith("https://")),
    "Every catalog vendor ships an https OpenAI-compatible endpoint");
True(AiVendors.All.Where(vendor => vendor.Id != "custom").All(vendor => vendor.Models.Length > 0),
    "Every named vendor offers model candidates for the dropdown");

// 对话日志：txt 按天分文件、页面只取最新一条、自定义目录不可写时回退默认目录。
var logRoot = Path.Combine(Path.GetTempPath(), "wcs-ai-log-" + Guid.NewGuid().ToString("N"));
var logConfig = new AiProjectConfigStore(logRoot, new AiOptions());
var logStore = new AiAskLogStore(logConfig, NullLogger<AiAskLogStore>.Instance);
var defaultLogDirectory = logConfig.DefaultLogDirectory("default");
var logEntry = new AiAskLogEntry("2026-11-29 11:38:31.123", "default", "offline", "rules-v1",
    "本项目有多少台堆垛机？", "共 5 台\n第二行带 | 竖线与 [方括号]", 12, "admin",
    "对象 159 个 · crane 5 / conveyor 152 · 版本 v3");
var logResult = logStore.AppendAsync("default", null, logEntry).GetAwaiter().GetResult();
True(string.Equals(logResult.Directory, defaultLogDirectory, StringComparison.OrdinalIgnoreCase),
    "Default conversation log lives under the project folder");
Equal("ask-" + DateTime.Now.ToString("yyyy-MM-dd") + ".txt", Path.GetFileName(logResult.File),
    "One txt file per day: the log is cut over at midnight");
var logText = File.ReadAllText(logResult.File);
True(logText.Contains("问：本项目有多少台堆垛机？") && logText.Contains("答：共 5 台"),
    "Question and answer are written as plain text");
True(logText.Contains("用户=admin") && logText.Contains("耗时=12ms") && logText.Contains("版本 v3"),
    "Header records actor, latency and evidence summary");
var logSnapshot = logStore.ReadLatestAsync("default", null).GetAwaiter().GetResult();
Equal("共 5 台\n第二行带 | 竖线与 [方括号]", logSnapshot.Entry?.Answer, "Latest entry round-trips a multi-line answer");
Equal("对象 159 个 · crane 5 / conveyor 152 · 版本 v3", logSnapshot.Entry?.Summary, "Evidence summary is kept");
Equal(12L, logSnapshot.Entry?.LatencyMs ?? -1, "Latency is parsed back");
logStore.AppendAsync("default", null, logEntry with { Question = "第二个问题", Answer = "第二个回答" }).GetAwaiter().GetResult();
Equal("第二个问题", logStore.ReadLatestAsync("default", null).GetAwaiter().GetResult().Entry?.Question,
    "Only the latest conversation is shown");
Equal("本项目有多少台堆垛机？", AiAskLogStore.ParseLatest(logText)?.Question, "Parser reads the last entry of a text block");
True(AiAskLogStore.ParseLatest("没有分隔线的文本") is null, "Text without a record parses to nothing");

var blockedPath = Path.Combine(logRoot, "blocked.txt");
File.WriteAllText(blockedPath, "occupied");
var fallback = logStore.AppendAsync("default", blockedPath, logEntry with { Question = "回退目录" }).GetAwaiter().GetResult();
True(string.Equals(fallback.Directory, defaultLogDirectory, StringComparison.OrdinalIgnoreCase) && fallback.File.Length > 0,
    "An unwritable custom directory falls back to the default one");
var customLogDirectory = Path.Combine(logRoot, "custom-logs");
var withLog = logConfig.SaveAsync("default", new AiProjectConfigRequest { Model = "deepseek-flash", LogDirectory = customLogDirectory }).GetAwaiter().GetResult();
var expectedLogDirectory = Path.GetFullPath(customLogDirectory);
Equal(expectedLogDirectory, withLog.LogDirectory, "Log directory is stored in project config");
var customResult = logStore.AppendAsync("default", withLog.LogDirectory, logEntry).GetAwaiter().GetResult();
True(string.Equals(customResult.Directory, expectedLogDirectory, StringComparison.OrdinalIgnoreCase),
    "Conversations go to the configured folder");
True(string.Equals(logStore.ResolveDirectoryAsync("default").GetAwaiter().GetResult(), customResult.Directory, StringComparison.OrdinalIgnoreCase),
    "Effective directory follows the saved config");
var listing = AiAskLogStore.ListDirectories(logRoot);
True(listing.Error is null && listing.Directories.Contains("custom-logs") && listing.Directories.Contains("default"),
    "Folder picker lists subfolders only");
True(!listing.Directories.Contains("blocked.txt"), "Folder picker never lists files");
var ancestor = AiAskLogStore.ListDirectories(Path.Combine(logRoot, "default", "missing", "deeper"));
True(string.Equals(ancestor.Path, Path.Combine(logRoot, "default"), StringComparison.OrdinalIgnoreCase),
    "A missing path climbs up to the nearest existing folder");
True(AiAskLogStore.ListDirectories(customLogDirectory).Parent is not null, "Non-root folders expose a parent for going up");
Equal("", AiProjectConfigStore.NormalizeLogDirectory("  "), "Blank log directory means the default one");
Throws<ArgumentException>(() => AiProjectConfigStore.NormalizeLogDirectory("relative\\logs"),
    "Log directory must be an absolute local path");
Throws<ArgumentException>(() => AiAskLogStore.EnsureWritable(blockedPath), "Unwritable folders are rejected before saving");
Throws<ArgumentException>(() => logConfig.SaveAsync("default", new AiProjectConfigRequest { LogDirectory = "relative" }).GetAwaiter().GetResult(),
    "Relative log directory is rejected on save");
True(JsonSerializer.Serialize(configStore.ToResponse("default", withLog)).Contains("logDirectoryEffective"),
    "Config response tells the page which log folder is effective");
Directory.Delete(logRoot, true);

Console.WriteLine("PASS: AI config is vendor-neutral; JS patch gate enforces baseline, uniqueness, blacklist and export.");
Console.WriteLine("PASS: per-project AI config masks keys, merges safely and offline Q&A cites real counts.");
Console.WriteLine("PASS: connectivity test accepts unsaved draft keys without persisting; vendor catalog feeds model dropdowns.");
Console.WriteLine("PASS: conversation log is plain txt cut over daily, exposes only the latest entry and falls back when the custom folder is unwritable.");

await CredentialBindingChecks.RunAsync();
await PlcProjectConcurrencyChecks.RunAsync(root);

// 数据库并发回归仅指向显式提供的本机全新测试库。
if (Environment.GetEnvironmentVariable("WCS_TEST_P1_DB") is { Length: > 0 } p1Database)
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(p1Database, "^wcs_p1_[a-f0-9]{12}$"))
        throw new InvalidOperationException("WCS_TEST_P1_DB 必须使用 wcs_p1_ 加 12 位十六进制随机后缀。");
    var options = new MySqlOptions
    {
        Host = "127.0.0.1",
        Port = int.Parse(Environment.GetEnvironmentVariable("MySql__Port") ?? "3306"),
        Database = p1Database,
        UserId = Environment.GetEnvironmentVariable("MySql__UserId") ?? throw new InvalidOperationException("缺少测试库用户。"),
        Password = Environment.GetEnvironmentVariable("MySql__Password") ?? "",
        PoolMax = 8
    };
    await using (var connection = new MySqlConnection(options.BuildConnectionString(includeDatabase: false)))
    {
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT 1 FROM information_schema.schemata WHERE schema_name = @name", connection);
        command.Parameters.AddWithValue("@name", p1Database);
        if (await command.ExecuteScalarAsync() is not null)
            throw new InvalidOperationException("P1 回归只允许使用全新的空数据库。");
    }
    var database = await AdminTransactionChecks.RunAsync(options);
    await ProjectBindingChecks.RunAsync(database, root);
    await SceneTransactionChecks.RunAsync(database, root);
}

static void Equal<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label}: expected {expected}, got {actual}.");
}

static void Throws<T>(Action action, string label) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"{label}: expected {typeof(T).Name}.");
}

static async Task AssertThrowsAsync<T>(Func<Task> action, string label) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"{label}: expected {typeof(T).Name}.");
}

static IEnumerable<ConnectionConfig> FailingConfigs(ConnectionConfig first)
{
    yield return first;
    throw new IOException("Synthetic configuration source failure.");
}

static void ThrowsStorage(Action action, string label)
{
    try { action(); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
    throw new InvalidOperationException($"{label}: expected a storage access failure.");
}

// 类型声明必须放在全部顶级语句与本地函数之后，否则 CS8803。
sealed class StubHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}
