using System.Text;
using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Data;
using DatabaseDdlMcp.Providers;

namespace DatabaseDdlMcp.Tools;

public sealed class SetupCommand(
    ProviderRegistry providers,
    IConnectionSecretStore secrets,
    CodexRegistrationService codexRegistration)
{
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Setup requires Windows Credential Manager and is available only on Windows.");
            return 2;
        }

        var configPath = SettingsLoader.ResolveConfigPath();
        Console.WriteLine("Database DDL MCP setup");
        Console.WriteLine($"Configuration: {configPath}");
        Console.WriteLine("Connection strings are entered without echo and stored in Windows Credential Manager.");
        Console.WriteLine();

        while (true)
        {
            PrintDatabaseList(configPath);
            Console.WriteLine("[A] Add or update a database  [R] Remove a database  [D] Run doctor  [C] Register in Codex  [Q] Quit");
            Console.Write("Select an action: ");
            var action = Console.ReadLine()?.Trim();
            if (action is null) return 0;
            try
            {
                switch (action?.ToUpperInvariant())
                {
                    case "A": await AddOrUpdateAsync(configPath, cancellationToken); break;
                    case "R": Remove(configPath); break;
                    case "D": return await DoctorCommand.RunAsync(providers, secrets, configPath, cancellationToken);
                    case "C": await codexRegistration.RegisterAsync(CodexRegistrationService.GetCurrentServerCommand(), cancellationToken); Console.WriteLine("MCP server registered in Codex."); break;
                    case "Q": return await FinishAsync(configPath, cancellationToken);
                    default: Console.WriteLine("Choose A, R, D, C or Q."); break;
                }
            }
            catch (Exception exception) when (exception is ConfigurationException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Action failed: {SafeMessage(exception)}");
            }

            Console.WriteLine();
        }
    }

    private async Task<int> FinishAsync(string configPath, CancellationToken cancellationToken)
    {
        var settings = SettingsLoader.LoadOrEmpty(configPath);
        settings.Validate(providers);
        if (settings.Databases.Count == 0 || Console.IsInputRedirected) return 0;

        Console.Write("Register this MCP in Codex now? [Y/n]: ");
        var response = Console.ReadLine()?.Trim();
        if (!string.IsNullOrWhiteSpace(response) && !string.Equals(response, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(response, "yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Configuration saved. Register later with setup → C.");
            return 0;
        }

        await codexRegistration.RegisterAsync(CodexRegistrationService.GetCurrentServerCommand(), cancellationToken);
        Console.WriteLine("MCP server registered in Codex. Restart Codex to load it.");
        return 0;
    }

    private void PrintDatabaseList(string configPath)
    {
        try
        {
            var settings = SettingsLoader.LoadOrEmpty(configPath);
            if (settings.Databases.Count == 0)
            {
                Console.WriteLine("No databases configured yet.");
                return;
            }

            Console.WriteLine("Configured databases:");
            foreach (var database in settings.Databases.OrderBy(database => database.Id, StringComparer.Ordinal))
            {
                Console.WriteLine($"  {database.Id} — {database.Name} ({database.Provider})");
            }
        }
        catch (ConfigurationException exception)
        {
            Console.WriteLine($"Configuration needs attention: {exception.Message}");
        }
    }

    private async Task AddOrUpdateAsync(string configPath, CancellationToken cancellationToken)
    {
        var settings = SettingsLoader.LoadOrEmpty(configPath);
        settings.Validate(providers);

        var id = Prompt("Database ID (letters, digits, period, underscore and hyphen): ");
        var existing = settings.Databases.SingleOrDefault(database => string.Equals(database.Id, id, StringComparison.Ordinal));
        if (existing is not null) Console.WriteLine($"Updating '{existing.Name}'. The old credential will remain until the replacement is tested and saved.");
        var name = Prompt("Display name: ");
        var provider = PromptProvider(existing?.Provider);
        Console.Write("Connection string (input hidden): ");
        var connectionString = ReadHidden();
        try
        {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ConfigurationException("The connection string cannot be empty.");

        try
        {
            var databaseProvider = providers.Get(provider);
            var tableNames = await databaseProvider.ListObjectsAsync(connectionString, DatabaseObjectKind.Table, cancellationToken);
            var procedureNames = await databaseProvider.ListObjectsAsync(connectionString, DatabaseObjectKind.Procedure, cancellationToken);
            var functionNames = await databaseProvider.ListObjectsAsync(connectionString, DatabaseObjectKind.Function, cancellationToken);
            Console.WriteLine($"Connection succeeded. Visible objects — tables: {tableNames.Count}, procedures: {procedureNames.Count}, functions: {functionNames.Count}.");
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Could not connect or read table metadata ({SafeExceptionCode(exception)}). Check the provider, server, database and read permissions. The connection string was not stored.");
        }

        var target = "DatabaseDdlMcp/Databases/" + Guid.NewGuid().ToString("N");
        var replacement = new DatabaseConfiguration(id, name, provider, target);
        var updatedEntries = settings.Databases
            .Where(database => !string.Equals(database.Id, id, StringComparison.Ordinal))
            .Append(replacement)
            .OrderBy(database => database.Id, StringComparer.Ordinal)
            .ToList();
        var updatedSettings = new AppSettings { Databases = updatedEntries };
        updatedSettings.Validate(providers);

        secrets.Store(target, connectionString);
        try
        {
            SettingsLoader.Save(configPath, updatedSettings);
        }
        catch
        {
            secrets.Delete(target);
            throw;
        }

        if (existing is not null)
        {
            try { secrets.Delete(existing.ConnectionStringCredentialTarget); }
            catch (ConfigurationException exception) { Console.WriteLine($"The old credential could not be removed: {exception.Message}"); }
        }

        Console.WriteLine($"Saved database '{id}'. The connection string was not written to the JSON file.");
        }
        finally
        {
            connectionString = string.Empty;
        }
    }

    private void Remove(string configPath)
    {
        var settings = SettingsLoader.Load(configPath);
        settings.Validate(providers);
        var id = Prompt("Database ID to remove: ");
        var entry = settings.Databases.SingleOrDefault(database => string.Equals(database.Id, id, StringComparison.Ordinal));
        if (entry is null)
        {
            Console.WriteLine($"Database ID '{id}' is not configured.");
            return;
        }

        var updated = new AppSettings
        {
            Databases = settings.Databases.Where(database => !string.Equals(database.Id, id, StringComparison.Ordinal)).ToList()
        };
        SettingsLoader.Save(configPath, updated);
        secrets.Delete(entry.ConnectionStringCredentialTarget);
        Console.WriteLine($"Removed '{id}' and its application-owned credential.");
    }

    private string PromptProvider(string? currentProvider)
    {
        var available = providers.List();
        Console.WriteLine("Available providers:");
        for (var index = 0; index < available.Count; index++)
        {
            var selected = string.Equals(available[index].Name, currentProvider, StringComparison.OrdinalIgnoreCase) ? " (current)" : "";
            Console.WriteLine($"  {index + 1}. {available[index].Name} — {available[index].Description}{selected}");
        }

        while (true)
        {
            Console.Write("Provider number: ");
            if (int.TryParse(Console.ReadLine(), out var selected) && selected >= 1 && selected <= available.Count)
            {
                return available[selected - 1].Name;
            }

            Console.WriteLine("Enter one of the listed numbers.");
        }
    }

    private static string Prompt(string label)
    {
        while (true)
        {
            Console.Write(label);
            var value = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(value)) return value;
            Console.WriteLine("A value is required.");
        }
    }

    private static string ReadHidden()
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("Setup requires an interactive terminal so the connection string can be entered without echo.");
        }

        var builder = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return builder.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (builder.Length > 0) builder.Length--;
                continue;
            }

            if (!char.IsControl(key.KeyChar)) builder.Append(key.KeyChar);
        }
    }

    private static string SafeExceptionCode(Exception exception) => exception switch
    {
        Microsoft.Data.SqlClient.SqlException sqlException => $"SQL Server error {sqlException.Number}",
        MySqlConnector.MySqlException mySqlException => $"MySQL error {mySqlException.Number}",
        _ => exception.GetType().Name
    };

    private static string SafeMessage(Exception exception) => exception is ConfigurationException
        ? exception.Message
        : $"{exception.GetType().Name}. No connection string was printed.";
}

public static class DoctorCommand
{
    public static async Task<int> RunAsync(
        ProviderRegistry providers,
        IConnectionSecretStore secrets,
        string configPath,
        CancellationToken cancellationToken = default)
    {
        Console.WriteLine("Database DDL MCP diagnostics");
        Console.WriteLine($"Configuration: {configPath}");
        Console.WriteLine($"Available providers: {string.Join(", ", providers.Names)}");

        AppSettings settings;
        try
        {
            settings = SettingsLoader.Load(configPath);
            settings.Validate(providers);
        }
        catch (ConfigurationException exception)
        {
            Console.WriteLine($"Configuration: FAILED — {exception.Message}");
            return 1;
        }

        if (settings.Databases.Count == 0)
        {
            Console.WriteLine("No databases are configured. Run 'setup' to add one.");
            return 0;
        }

        var failures = 0;
        foreach (var database in settings.Databases)
        {
            try
            {
                var connectionString = secrets.Resolve(database.ConnectionStringCredentialTarget);
                var provider = providers.Get(database.Provider);
                var tables = await provider.ListObjectsAsync(connectionString, DatabaseObjectKind.Table, cancellationToken);
                var procedures = await provider.ListObjectsAsync(connectionString, DatabaseObjectKind.Procedure, cancellationToken);
                var functions = await provider.ListObjectsAsync(connectionString, DatabaseObjectKind.Function, cancellationToken);
                Console.WriteLine($"{database.Id} ({database.Provider}): OK — tables: {tables.Count}, procedures: {procedures.Count}, functions: {functions.Count}.");
            }
            catch (Exception exception)
            {
                failures++;
                var code = exception switch
                {
                    Microsoft.Data.SqlClient.SqlException sqlException => $"SQL Server error {sqlException.Number}",
                    MySqlConnector.MySqlException mySqlException => $"MySQL error {mySqlException.Number}",
                    ConfigurationException => exception.Message,
                    _ => exception.GetType().Name
                };
                Console.WriteLine($"{database.Id} ({database.Provider}): FAILED — {code}. Connection details were omitted.");
            }
        }

        Console.WriteLine(failures == 0 ? "All configured databases passed diagnostics." : $"{failures} database connection(s) need attention.");
        return failures == 0 ? 0 : 1;
    }
}

public static class UninstallCleanupCommand
{
    public static async Task<int> RunAsync(IConnectionSecretStore secrets, CodexRegistrationService codexRegistration)
    {
        var currentCommand = CodexRegistrationService.GetCurrentServerCommand();
        try
        {
            await codexRegistration.UnregisterIfOwnedAsync(currentCommand);
        }
        catch
        {
            Console.Error.WriteLine("Could not verify or remove the Codex MCP entry. Configuration and credentials were left unchanged. Check that the Codex CLI is available, then retry uninstall or remove the entry manually with: codex mcp remove database-ddl-mcp");
            return 1;
        }

        var configPath = SettingsLoader.ResolveConfigPath();
        try
        {
            var settings = SettingsLoader.LoadOrEmpty(configPath);
            foreach (var database in settings.Databases)
            {
                if (database.ConnectionStringCredentialTarget.StartsWith("DatabaseDdlMcp/Databases/", StringComparison.Ordinal))
                {
                    secrets.Delete(database.ConnectionStringCredentialTarget);
                }
            }

            if (File.Exists(configPath)) File.Delete(configPath);
            var directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ConfigurationException)
        {
            Console.Error.WriteLine("Could not remove all configuration and referenced credentials. They were left in place so cleanup can be retried safely.");
            Console.Error.WriteLine(configPath);
            return 1;
        }

        return 0;
    }
}
