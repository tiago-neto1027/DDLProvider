using System.Text.Json;
using System.Text.RegularExpressions;
using DatabaseDdlMcp.Data;

namespace DatabaseDdlMcp.Config;

public sealed class AppSettings
{
    public List<DatabaseConfiguration> Databases { get; init; } = [];

    public void Validate(ProviderRegistry registry)
    {
        if (Databases is null)
        {
            throw new ConfigurationException("Databases must be an array in appsettings.json.");
        }

        var duplicateId = Databases
            .Where(database => database is not null)
            .GroupBy(database => database.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateId is not null)
        {
            throw new ConfigurationException($"Database ID '{duplicateId.Key}' is configured more than once.");
        }

        foreach (var database in Databases)
        {
            if (database is null)
            {
                throw new ConfigurationException("Databases cannot contain null entries.");
            }

            if (string.IsNullOrWhiteSpace(database.Id) || !Regex.IsMatch(database.Id, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$"))
            {
                throw new ConfigurationException("Each database Id must start with a letter or digit and contain only letters, digits, period, underscore or hyphen (up to 64 characters).");
            }

            if (string.IsNullOrWhiteSpace(database.Name) || database.Name.Length > 128)
            {
                throw new ConfigurationException($"Database '{database.Id}' must have a name of 1 to 128 characters.");
            }

            if (string.IsNullOrWhiteSpace(database.Provider) || !registry.TryGet(database.Provider, out _))
            {
                throw new ConfigurationException($"Provider for database '{database.Id}' must be one of: {string.Join(", ", registry.Names)}.");
            }

            CredentialTargetName.Validate(database.ConnectionStringCredentialTarget, $"Credential target for database '{database.Id}'");
            if (!database.ConnectionStringCredentialTarget.StartsWith("DatabaseDdlMcp/Databases/", StringComparison.Ordinal))
            {
                throw new ConfigurationException($"Credential target for database '{database.Id}' must use the DatabaseDdlMcp/Databases/ prefix so setup and uninstall only manage credentials owned by this application.");
            }
        }
    }
}

public sealed record DatabaseConfiguration(
    string Id,
    string Name,
    string Provider,
    string ConnectionStringCredentialTarget);

public static class SettingsLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string ResolveConfigPath()
    {
        var overridePath = Environment.GetEnvironmentVariable("DATABASE_DDL_MCP_CONFIG");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "DatabaseDdlMcp", "appsettings.json");
    }

    public static AppSettings Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new ConfigurationException(
                $"Configuration file not found: {path}{Environment.NewLine}" +
                "Run the installed application with the 'setup' command to add database connections. Connection strings are stored in Windows Credential Manager, not in this file.");
        }

        try
        {
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings ?? throw new ConfigurationException($"Configuration file is empty or invalid: {path}");
        }
        catch (JsonException)
        {
            throw new ConfigurationException($"Configuration file is not valid JSON: {path}");
        }
        catch (IOException)
        {
            throw new ConfigurationException($"Could not read configuration file: {path}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Access denied while reading configuration file: {path}");
        }
    }

    public static AppSettings LoadOrEmpty(string path) => File.Exists(path) ? Load(path) : new AppSettings();

    public static void Save(string path, AppSettings settings)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ConfigurationException("Configuration path must include a directory.");
        }

        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporaryPath, path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporaryPath);
            throw new ConfigurationException($"Could not save configuration file: {path}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public static class CredentialTargetName
{
    private static readonly Regex TargetPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._/-]{0,255}$", RegexOptions.CultureInvariant);

    public static void Validate(string value, string settingName)
    {
        if (string.IsNullOrWhiteSpace(value) || !TargetPattern.IsMatch(value))
        {
            throw new ConfigurationException($"{settingName} must be a Windows Credential Manager target name using letters, digits, period, underscore, hyphen or slash (up to 256 characters).");
        }
    }
}

public sealed class ConfigurationException(string message) : Exception(message);
