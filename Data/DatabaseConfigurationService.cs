using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Providers;

namespace DatabaseDdlMcp.Data;

public sealed class DatabaseConfigurationService(AppSettings settings, ProviderRegistry providers, IConnectionSecretStore secrets)
{
    public IReadOnlyList<DatabaseConfiguration> GetDatabases() => settings.Databases
        .OrderBy(database => database.Id, StringComparer.Ordinal)
        .ToArray();

    public (DatabaseConfiguration Entry, IDatabaseProvider Provider, string ConnectionString) ResolveDatabase(string databaseId)
    {
        var entry = settings.Databases.SingleOrDefault(item => string.Equals(item.Id, databaseId, StringComparison.Ordinal));
        if (entry is null)
        {
            throw new ConfigurationException($"Database ID '{databaseId}' is not configured in appsettings.json.");
        }

        var provider = providers.Get(entry.Provider);
        var connectionString = secrets.Resolve(entry.ConnectionStringCredentialTarget);
        return (entry, provider, connectionString);
    }
}
