using DatabaseDdlMcp.Data;

namespace DatabaseDdlMcp.Providers;

public interface IDatabaseProvider
{
    string Name { get; }
    string Description { get; }

    Task<IReadOnlyList<string>> ListObjectsAsync(
        string connectionString,
        DatabaseObjectKind kind,
        CancellationToken cancellationToken);

    Task<string?> GetObjectDdlAsync(
        string connectionString,
        DatabaseObjectKind kind,
        string objectName,
        CancellationToken cancellationToken);
}
