using System.Text.RegularExpressions;

namespace DatabaseDdlMcp.Providers;

internal static class SqlIdentifiers
{
    private static readonly Regex SafeParts = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string[] ParseQualifiedName(string value, int minimumParts = 1, int maximumParts = 2)
    {
        var parts = value.Split('.');
        if (parts.Length < minimumParts || parts.Length > maximumParts || parts.Any(part => !SafeParts.IsMatch(part)))
        {
            throw new InvalidOperationException("Configured table name contains unsupported identifier characters.");
        }

        return parts;
    }

    public static string[] ParseSqlServerObjectName(string value)
    {
        var separator = value.IndexOf('.');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new InvalidOperationException("SQL Server object names must be schema-qualified.");
        }

        var parts = new[] { value[..separator], value[(separator + 1)..] };
        if (parts.Any(part => part.Length > 128 || part.Contains('\0')))
        {
            throw new InvalidOperationException("SQL Server object name contains an invalid identifier.");
        }

        return parts;
    }

    public static string ValidateMySqlObjectName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || value.Contains('\0'))
        {
            throw new InvalidOperationException("MySQL object name contains an invalid identifier.");
        }

        return value;
    }

    public static string QuoteSqlServer(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";
    public static string QuoteMySql(string value) => "`" + value.Replace("`", "``", StringComparison.Ordinal) + "`";
}
