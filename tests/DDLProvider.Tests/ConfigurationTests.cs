using System.Text.Json;
using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Data;
using DatabaseDdlMcp.Providers;
using DatabaseDdlMcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DDLProvider.Tests;

public sealed class CredentialManagerFactAttribute : FactAttribute
{
    public CredentialManagerFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_CREDENTIAL_MANAGER_TESTS"), "1", StringComparison.Ordinal))
        {
            Skip = "Set RUN_CREDENTIAL_MANAGER_TESTS=1 in an unrestricted Windows user session to exercise the real Credential Manager APIs.";
        }
    }
}

public sealed class ConfigurationTests
{
    private static readonly ProviderRegistry Registry = new([new SqlServerProvider(), new MySqlProvider()]);

    [Fact]
    public void SettingsLoaderReadsLocalDatabaseGroup()
    {
        var path = TemporaryFile();
        try
        {
            File.WriteAllText(path, """
                {"Databases":[{"Id":"crm-prod","Name":"CRM Production","Provider":"mysql","ConnectionStringCredentialTarget":"DatabaseDdlMcp/Databases/abc123"}]}
                """);
            var settings = SettingsLoader.Load(path);
            settings.Validate(Registry);
            var database = Assert.Single(settings.Databases);
            Assert.Equal("crm-prod", database.Id);
            Assert.Equal("mysql", database.Provider);
            Assert.Equal("DatabaseDdlMcp/Databases/abc123", database.ConnectionStringCredentialTarget);
        }
        finally { DeleteFile(path); }
    }

    [Fact]
    public void SettingsSaveUsesAtomicFileAndNeverContainsConnectionString()
    {
        var path = TemporaryFile();
        const string connectionString = "Server=private;Password=secret-marker";
        try
        {
            SettingsLoader.Save(path, Settings(new DatabaseConfiguration("crm", "CRM", "mysql", "DatabaseDdlMcp/Databases/id1")));
            var json = File.ReadAllText(path);
            Assert.Contains("DatabaseDdlMcp/Databases/id1", json, StringComparison.Ordinal);
            Assert.DoesNotContain(connectionString, json, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-marker", json, StringComparison.Ordinal);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { DeleteFile(path); }
    }

    [Theory]
    [InlineData("invalid id", "CRM", "mysql", "DatabaseDdlMcp/Databases/id")]
    [InlineData("crm", "", "mysql", "DatabaseDdlMcp/Databases/id")]
    [InlineData("crm", "CRM", "postgres", "DatabaseDdlMcp/Databases/id")]
    [InlineData("crm", "CRM", "mysql", "Server=host;Password=secret")]
    [InlineData("crm", "CRM", "mysql", "OtherApp/credential")]
    public void SettingsRejectInvalidEntriesWithoutEchoingSecret(string id, string name, string provider, string target)
    {
        var settings = Settings(new DatabaseConfiguration(id, name, provider, target));
        var error = Assert.Throws<ConfigurationException>(() => settings.Validate(Registry));
        Assert.DoesNotContain("secret", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsRejectDuplicateIds()
    {
        var settings = Settings(
            new DatabaseConfiguration("crm", "CRM", "mysql", "DatabaseDdlMcp/Databases/id1"),
            new DatabaseConfiguration("crm", "CRM Copy", "mysql", "DatabaseDdlMcp/Databases/id2"));

        var error = Assert.Throws<ConfigurationException>(() => settings.Validate(Registry));

        Assert.Contains("more than once", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderNamesAreDiscoveredFromInstalledProviders()
    {
        Assert.Equal(new[] { "mysql", "sqlserver" }, Registry.Names);
        Assert.Equal("sqlserver", Registry.Get("SQLSERVER").Name);
        Assert.Throws<ConfigurationException>(() => Registry.Get("postgres"));
    }

    [CredentialManagerFact]
    public void WindowsCredentialManagerRoundTripsAnApplicationOwnedTestCredential()
    {
        if (!OperatingSystem.IsWindows()) return;

        var target = "DatabaseDdlMcp/Databases/Test_" + Guid.NewGuid().ToString("N");
        const string secret = "Server=localhost;Password=test-only-marker";
        var store = new WindowsCredentialManagerSecretStore();
        try
        {
            store.Store(target, secret);
            Assert.Equal(secret, store.Resolve(target));
        }
        finally
        {
            store.Delete(target);
        }

        Assert.Throws<ConfigurationException>(() => store.Resolve(target));
    }

    [Fact]
    public void MissingConfigurationExplainsSetupCommandAndPath()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var error = Assert.Throws<ConfigurationException>(() => SettingsLoader.Load(path));
        Assert.Contains(path, error.Message, StringComparison.Ordinal);
        Assert.Contains("setup", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password=", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LocalConfigurationResolvesDatabaseByExactIdAndConfiguredProvider()
    {
        const string target = "DatabaseDdlMcp/Databases/ref1";
        const string secret = "Server=private;Password=secret-marker";
        var settings = Settings(new DatabaseConfiguration("crm-prod", "CRM", "mysql", target));
        var secrets = new InMemorySecretStore();
        secrets.Store(target, secret);
        var service = new DatabaseConfigurationService(settings, Registry, secrets);

        var (entry, provider, connectionString) = service.ResolveDatabase("crm-prod");

        Assert.Equal("mysql", provider.Name);
        Assert.Equal("CRM", entry.Name);
        Assert.Equal(secret, connectionString);
        Assert.Throws<ConfigurationException>(() => service.ResolveDatabase("CRM-PROD"));
    }

    [Fact]
    public void ShowDatabasesExposesOnlyPublicConfigurationFields()
    {
        const string target = "DatabaseDdlMcp/Databases/secret-reference";
        var settings = Settings(new DatabaseConfiguration("crm", "CRM", "mysql", target));
        var secrets = new InMemorySecretStore();
        var service = new DatabaseConfigurationService(settings, Registry, secrets);
        var tools = new DatabaseTools(service, Registry, NullLogger<DatabaseTools>.Instance);

        var result = tools.ShowDatabases();

        Assert.True(result.Success);
        var database = Assert.Single(result.Data!);
        Assert.Equal("crm", database.Id);
        Assert.DoesNotContain(target, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowObjectsUsesExactMatchingAndReturnsInventoryWithoutDdl()
    {
        const string target = "DatabaseDdlMcp/Databases/ref2";
        var provider = new FakeProvider("mysql", ["orders", "OrderLines"], new Dictionary<string, string?>
        {
            ["orders"] = "CREATE TABLE orders (id int);"
        });
        var registry = new ProviderRegistry([provider]);
        var settings = Settings(new DatabaseConfiguration("sales", "Sales", "mysql", target));
        var secrets = new InMemorySecretStore();
        secrets.Store(target, "secret-connection");
        var tools = new DatabaseTools(new DatabaseConfigurationService(settings, registry, secrets), registry, NullLogger<DatabaseTools>.Instance);

        var inventory = await tools.ShowTables("sales", null, CancellationToken.None);
        var exact = await tools.ShowTables("sales", ["orders", "ORDERS", "missing", "orders; DROP TABLE orders"], CancellationToken.None);

        Assert.Equal("inventory", inventory.Data!.Mode);
        Assert.All(inventory.Data.Objects, item => Assert.Null(item.Ddl));
        Assert.Equal("CREATE TABLE orders (id int);", Assert.Single(exact.Data!.Objects).Ddl);
        Assert.Equal(new[] { "ORDERS", "missing", "orders; DROP TABLE orders" }, exact.Data.MissingNames);
    }

    [Fact]
    public async Task ToolErrorsDoNotExposeTheResolvedConnectionString()
    {
        const string target = "DatabaseDdlMcp/Databases/ref-secret";
        const string secret = "Server=private;Password=secret-marker";
        var provider = new FakeProvider("mysql", [], new Dictionary<string, string?>(), new InvalidOperationException("driver echoed " + secret));
        var registry = new ProviderRegistry([provider]);
        var secrets = new InMemorySecretStore();
        secrets.Store(target, secret);
        var tools = new DatabaseTools(new DatabaseConfigurationService(Settings(new DatabaseConfiguration("db", "DB", "mysql", target)), registry, secrets), registry, NullLogger<DatabaseTools>.Instance);

        var result = await tools.ShowTables("db", null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LargeDefinitionReturnsHashAndChunksWhichReassembleExactly()
    {
        const string target = "DatabaseDdlMcp/Databases/ref3";
        var ddl = "CREATE PROCEDURE p AS\n" + string.Concat(Enumerable.Repeat("SELECT N'🧪';\n", 900));
        var provider = new FakeProvider("mysql", ["p"], new Dictionary<string, string?> { ["p"] = ddl });
        var registry = new ProviderRegistry([provider]);
        var secrets = new InMemorySecretStore();
        secrets.Store(target, "secret-connection");
        var tools = new DatabaseTools(new DatabaseConfigurationService(Settings(new DatabaseConfiguration("routines", "Routines", "mysql", target)), registry, secrets), registry, NullLogger<DatabaseTools>.Instance);

        var initial = await tools.ShowProcedures("routines", ["p"], CancellationToken.None);
        var descriptor = Assert.Single(initial.Data!.Objects);
        Assert.Null(descriptor.Ddl);
        Assert.True(descriptor.RequiresChunks);
        Assert.True(descriptor.ChunkCount > 1);

        var pieces = new List<string>();
        for (var index = 0; index < descriptor.ChunkCount; index++)
        {
            var chunk = await tools.GetDdlChunk("routines", "procedure", "p", index, descriptor.DefinitionHash!, CancellationToken.None);
            Assert.True(chunk.Success);
            pieces.Add(chunk.Data!.DdlChunk);
        }

        Assert.Equal(ddl, string.Concat(pieces));
        Assert.All(pieces, piece => Assert.InRange(DdlChunker.Describe(piece).CharacterLength, 1, DdlChunker.ChunkSize));
    }

    [Fact]
    public async Task ChunkRetrievalRejectsChangedDefinitionAndInvalidChunk()
    {
        const string target = "DatabaseDdlMcp/Databases/ref4";
        var definitions = new Dictionary<string, string?>(StringComparer.Ordinal) { ["p"] = new string('x', 4001) };
        var provider = new FakeProvider("mysql", ["p"], definitions);
        var registry = new ProviderRegistry([provider]);
        var secrets = new InMemorySecretStore();
        secrets.Store(target, "secret-connection");
        var tools = new DatabaseTools(new DatabaseConfigurationService(Settings(new DatabaseConfiguration("routines", "Routines", "mysql", target)), registry, secrets), registry, NullLogger<DatabaseTools>.Instance);
        var initial = await tools.ShowProcedures("routines", ["p"], CancellationToken.None);
        var descriptor = Assert.Single(initial.Data!.Objects);

        definitions["p"] = new string('y', 4001);
        var changed = await tools.GetDdlChunk("routines", "procedure", "p", 0, descriptor.DefinitionHash!, CancellationToken.None);
        var wrongIndex = await tools.GetDdlChunk("routines", "procedure", "p", 10, DdlChunker.Describe(definitions["p"]!).Hash, CancellationToken.None);

        Assert.False(changed.Success);
        Assert.Contains("changed", changed.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.False(wrongIndex.Success);
        Assert.Contains("chunkIndex", wrongIndex.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiObjectDdlAboveLimitIsRejectedWithoutPartialDefinitions()
    {
        const string target = "DatabaseDdlMcp/Databases/ref5";
        var names = Enumerable.Range(0, 3).Select(index => "table" + index).ToArray();
        var definitions = names.ToDictionary(name => name, _ => (string?)new string('x', 2000));
        var provider = new FakeProvider("mysql", names, definitions);
        var registry = new ProviderRegistry([provider]);
        var secrets = new InMemorySecretStore();
        secrets.Store(target, "secret-connection");
        var tools = new DatabaseTools(new DatabaseConfigurationService(Settings(new DatabaseConfiguration("db", "DB", "mysql", target)), registry, secrets), registry, NullLogger<DatabaseTools>.Instance);

        var result = await tools.ShowTables("db", names, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("No definitions were returned", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void DdlChunkerKeepsUnicodeScalarsIntact()
    {
        var ddl = string.Concat(Enumerable.Repeat("ab🧪", 1000));
        var description = DdlChunker.Describe(ddl);
        var chunks = Enumerable.Range(0, description.ChunkCount).Select(index => DdlChunker.GetChunk(ddl, index, description));
        Assert.Equal(ddl, string.Concat(chunks));
    }

    private static AppSettings Settings(params DatabaseConfiguration[] databases) => new() { Databases = databases.ToList() };
    private static string TemporaryFile() => Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
    private static void DeleteFile(string path) { if (File.Exists(path)) File.Delete(path); if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp"); }

    private sealed class InMemorySecretStore : IConnectionSecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public string Resolve(string credentialTarget) => _values.TryGetValue(credentialTarget, out var value)
            ? value
            : throw new ConfigurationException($"Credential '{credentialTarget}' was not found.");
        public void Store(string credentialTarget, string connectionString) => _values[credentialTarget] = connectionString;
        public void Delete(string credentialTarget) => _values.Remove(credentialTarget);
    }

    private sealed class FakeProvider(string name, IReadOnlyList<string> names, IDictionary<string, string?> definitions, Exception? listFailure = null) : IDatabaseProvider
    {
        public string Name => name;
        public string Description => name;
        public Task<IReadOnlyList<string>> ListObjectsAsync(string connectionString, DatabaseObjectKind kind, CancellationToken cancellationToken) =>
            listFailure is null ? Task.FromResult(names) : Task.FromException<IReadOnlyList<string>>(listFailure);
        public Task<string?> GetObjectDdlAsync(string connectionString, DatabaseObjectKind kind, string objectName, CancellationToken cancellationToken) =>
            Task.FromResult(definitions.TryGetValue(objectName, out var ddl) ? ddl : null);
    }
}
