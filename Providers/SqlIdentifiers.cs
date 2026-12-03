using System.Text;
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
        if (value.Length > 0 && value[0] == '[')
        {
            var position = 0;
            var schema = ReadBracketedPart(value, ref position);
            if (position >= value.Length || value[position++] != '.')
            {
                throw new InvalidOperationException("SQL Server object names must be schema-qualified.");
            }

            var name = ReadBracketedPart(value, ref position);
            if (position != value.Length)
            {
                throw new InvalidOperationException("SQL Server object name contains invalid qualification syntax.");
            }

            ValidateSqlServerPart(schema, name);
            return [schema, name];
        }

        var separator = value.IndexOf('.');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new InvalidOperationException("SQL Server object names must be schema-qualified.");
        }

        var parts = new[] { value[..separator], value[(separator + 1)..] };
        ValidateSqlServerPart(parts[0], parts[1]);
        return parts;
    }

    public static string FormatSqlServerObjectName(string schema, string name) =>
        schema.Contains('.', StringComparison.Ordinal) || (schema.Length > 0 && schema[0] == '[')
            ? $"{QuoteSqlServer(schema)}.{QuoteSqlServer(name)}"
            : $"{schema}.{name}";

    private static void ValidateSqlServerPart(string schema, string name)
    {
        if (string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(name) ||
            schema.Length > 128 || name.Length > 128 || schema.Contains('\0') || name.Contains('\0'))
        {
            throw new InvalidOperationException("SQL Server object name contains an invalid identifier.");
        }
    }

    private static string ReadBracketedPart(string value, ref int position)
    {
        if (position >= value.Length || value[position++] != '[')
        {
            throw new InvalidOperationException("SQL Server object name contains invalid qualification syntax.");
        }

        var result = new StringBuilder();
        while (position < value.Length)
        {
            var character = value[position++];
            if (character != ']')
            {
                result.Append(character);
                continue;
            }

            if (position < value.Length && value[position] == ']')
            {
                result.Append(']');
                position++;
                continue;
            }

            return result.ToString();
        }

        throw new InvalidOperationException("SQL Server object name contains an unterminated quoted identifier.");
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
