using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Data;
using DatabaseDdlMcp.Providers;
using DatabaseDdlMcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var providers = new IDatabaseProvider[]
{
    new SqlServerProvider(),
    new MySqlProvider()
};
var registry = new ProviderRegistry(providers);
var secrets = new WindowsCredentialManagerSecretStore();
var codexRegistration = new CodexRegistrationService();
var configPath = SettingsLoader.ResolveConfigPath();

if (args.Length > 0)
{
    switch (args[0].ToLowerInvariant())
    {
        case "setup":
            return await new SetupCommand(registry, secrets, codexRegistration).RunAsync();
        case "doctor":
            return await DoctorCommand.RunAsync(registry, secrets, configPath);
        case "uninstall-cleanup":
            return await UninstallCleanupCommand.RunAsync(secrets, codexRegistration);
        case "--self-test":
            Console.WriteLine($"Database DDL MCP startup check passed. Providers: {string.Join(", ", registry.Names)}.");
            return 0;
        case "--help":
        case "-h":
        case "help":
            Console.WriteLine("Database DDL MCP commands:");
            Console.WriteLine("  setup               Add, update or remove database connections and register with Codex");
            Console.WriteLine("  doctor              Validate local configuration, credentials and connections");
            Console.WriteLine("  uninstall-cleanup   Remove this installation's Codex registration and user data");
            Console.WriteLine("  (no arguments)      Start the MCP STDIO server");
            return 0;
        default:
            Console.Error.WriteLine($"Unknown command '{args[0]}'. Run with --help for available commands.");
            return 2;
    }
}

AppSettings settings;
try
{
    settings = SettingsLoader.Load(configPath);
    settings.Validate(registry);
}
catch (ConfigurationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(registry);
builder.Services.AddSingleton<IConnectionSecretStore>(secrets);
builder.Services.AddSingleton<DatabaseConfigurationService>();
builder.Services.AddSingleton<DatabaseTools>();
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
return 0;
