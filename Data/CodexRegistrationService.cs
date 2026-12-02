using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace DatabaseDdlMcp.Data;

public sealed class CodexRegistrationService
{
    public const string ServerName = "database-ddl-mcp";

    public async Task RegisterAsync(McpServerCommand command, CancellationToken cancellationToken = default)
    {
        var existing = await GetConfigurationAsync(cancellationToken);
        if (existing.Exists)
        {
            if (!IsOwnedRegistration(existing.Json, command))
            {
                throw new InvalidOperationException($"Codex already has an MCP named '{ServerName}' that does not point to this installation. It was left unchanged; remove or rename that entry manually before registering this server.");
            }

            return;
        }

        await RunCodexAsync(["mcp", "add", ServerName, "--", command.ExecutablePath, .. command.Arguments], cancellationToken);
    }

    public async Task<bool> UnregisterIfOwnedAsync(McpServerCommand command, CancellationToken cancellationToken = default)
    {
        var existing = await GetConfigurationAsync(cancellationToken);
        if (!existing.Exists || !IsOwnedRegistration(existing.Json, command)) return false;
        await RunCodexAsync(["mcp", "remove", ServerName], cancellationToken);
        return true;
    }

    public static McpServerCommand GetCurrentServerCommand()
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Could not determine the installed executable path.");
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
            var entryAssemblyPath = string.IsNullOrWhiteSpace(assemblyName)
                ? null
                : Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            if (string.IsNullOrWhiteSpace(entryAssemblyPath) || !File.Exists(entryAssemblyPath))
            {
                throw new InvalidOperationException("Could not locate the MCP assembly for Codex registration. Run the published executable or the setup command from the project directory.");
            }

            return new McpServerCommand(processPath, [Path.GetFullPath(entryAssemblyPath)]);
        }

        return new McpServerCommand(processPath, []);
    }

    private static bool IsOwnedRegistration(string json, McpServerCommand expected)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("transport", out var transport) ||
                !transport.TryGetProperty("command", out var commandElement)) return false;
            var executablePath = commandElement.GetString();
            if (string.IsNullOrWhiteSpace(executablePath) || !PathsEqual(executablePath, expected.ExecutablePath)) return false;
            if (!transport.TryGetProperty("args", out var argsElement) || argsElement.ValueKind != JsonValueKind.Array) return expected.Arguments.Count == 0;
            var arguments = argsElement.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
            return arguments.SequenceEqual(expected.Arguments, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task<(bool Exists, string Json)> GetConfigurationAsync(CancellationToken cancellationToken)
    {
        try
        {
            var json = await RunCodexAsync(["mcp", "get", ServerName, "--json"], cancellationToken, allowFailure: true);
            if (string.IsNullOrWhiteSpace(json)) return (false, "");
            using var document = JsonDocument.Parse(json);
            return (true, json);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Codex returned an unrecognized MCP configuration response; no settings were changed.");
        }
    }

    private static async Task<string> RunCodexAsync(string[] arguments, CancellationToken cancellationToken, bool allowFailure = false)
    {
        var startInfo = new ProcessStartInfo("codex") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the Codex CLI. Ensure 'codex' is available in PATH.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0 && !allowFailure)
        {
            throw new InvalidOperationException($"Codex CLI operation failed with exit code {process.ExitCode}. {FirstUsefulLine(error)}");
        }

        return process.ExitCode == 0 ? output : "";
    }

    private static string FirstUsefulLine(string value) => value
        .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim())
        .FirstOrDefault(line => line.Length > 0) ?? "Check that Codex CLI is installed and available in PATH.";
}

public sealed record McpServerCommand(string ExecutablePath, IReadOnlyList<string> Arguments);
