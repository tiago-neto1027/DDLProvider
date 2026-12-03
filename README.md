# Database DDL MCP

A local .NET 10 MCP server for listing configured SQL Server and MySQL objects and reading their DDL over STDIO.

## What it does

- Lists the providers installed in this build.
- Lists the databases configured in the current Windows user's local JSON file.
- Lists tables, stored procedures and functions by configured database ID.
- Returns DDL only for exact object-name matches. SQL Server names use `schema.object`; MySQL names are simple names in the configured database.
- Returns large definitions in bounded chunks and detects if an object changes while its chunks are being read.
- Does not execute arbitrary SQL or return table rows.

## Security model

The database list is local to each user. The JSON file contains only IDs, display names, provider names and Windows Credential Manager target references. Setup stores connection strings as per-user Generic Credentials; it never writes them to JSON, Codex configuration, command-line arguments, tool responses or logs.

The MCP process itself needs network access to the target databases and runs with the current user's Windows permissions. Codex receives only the fixed metadata and DDL results exposed by the MCP tools. This is an indirect access boundary, not process isolation against other programs running as the same Windows user. Keep the database account read-only and grant only the metadata and definition permissions needed. The MCP does not change Codex sandbox or network settings.

Credential Manager protects secrets at rest, but does not isolate them from other processes running as the same user. Object names and DDL can also be sensitive; configure only databases whose schema information may be sent to the agent.

## Install and configure

The v1 release will be a per-user Windows x64 installer. It will not require administrator rights or a separately installed .NET runtime. The installer is unsigned; Windows SmartScreen or company policy may warn or block it.

1. Download the installer and its `.sha256` file from the project's GitHub release.
2. Verify the downloaded file in PowerShell:

   ```powershell
   Get-FileHash .\DatabaseDdlMcp-Setup-<version>-win-x64.exe -Algorithm SHA256
   ```

   Compare the displayed hash with the release's `.sha256` value before running the installer.

3. Run the installer for the current user. It installs under `%LOCALAPPDATA%\Programs\DatabaseDdlMcp` without administrator rights. Start **Database DDL MCP → Setup** from the Start menu to configure it.
4. Choose **Add or update a database**. Enter a stable ID, display name, provider and connection string. The connection-string prompt does not echo input. Setup tests the connection and metadata access before saving the credential and configuration.
5. Add each database this user needs. Choose **Run doctor** to recheck all entries. Choose **Register in Codex** to add the MCP server through the Codex CLI, then restart Codex.

The setup can also be started later from PowerShell:

```powershell
& "$env:LOCALAPPDATA\Programs\DatabaseDdlMcp\DDLProvider.exe" setup
```

The default configuration path is `%LOCALAPPDATA%\DatabaseDdlMcp\appsettings.json`. To use a different file, set `DATABASE_DDL_MCP_CONFIG` for the MCP process. The generated JSON has this shape:

```json
{
  "Databases": [
    {
      "Id": "crm-prod",
      "Name": "CRM Production",
      "Provider": "mysql",
      "ConnectionStringCredentialTarget": "DatabaseDdlMcp/Databases/0123456789abcdef0123456789abcdef"
    }
  ]
}
```

Do not put connection strings or passwords in this file. Setup generates credential target references; the actual values live in Credential Manager. Each Windows user configures their own connection strings. Copying a JSON file to another workstation does not copy the credentials and the references must be reconfigured there.

If the Codex MCP name `database-ddl-mcp` already exists and points to a different executable, setup leaves it untouched and reports the conflict. Resolve the conflict manually before registering this installation.

## Tools

- `show_providers()` — lists installed providers (`mysql`, `sqlserver` in the standard build).
- `show_databases()` — returns configured database IDs, display names and providers; never returns credential references or values.
- `show_tables(databaseId, names?)`
- `show_procedures(databaseId, names?)`
- `show_functions(databaseId, names?)`
- `get_ddl_chunk(databaseId, objectType, name, chunkIndex, expectedHash)` — returns one chunk of a large definition.

If `names` is omitted or empty, the object tools return names without DDL. With names supplied, they do exact matching. Missing objects are reported separately from objects whose definitions cannot be read because of permissions or encryption.

Inline DDL is limited to 4,000 Unicode characters per tool response. A larger definition is returned as a descriptor containing its character count, SHA-256 hash and chunk count. Retrieve chunks in zero-based order using that hash as `expectedHash`. Each chunk contains at most 3,000 Unicode characters. Join the chunks in order to reconstruct the definition. If the object changes, the tool rejects the old hash; request the definition again to start over. Multi-object requests that would exceed the response limit fail without returning partial DDL; split them into smaller calls.

## Permissions

Create dedicated database accounts and avoid administrative accounts.

- SQL Server 2017 or later is required. Metadata visibility requires appropriate permissions such as `VIEW DEFINITION` at the narrowest needed scope. The provider reads system metadata and module definitions; it does not select table rows.
- MySQL requires permissions to list objects and run the native `SHOW CREATE` statements. Depending on server version and grants, stored routine definitions may also require `SHOW_ROUTINE`.
- Network access is needed from the machine running the MCP process to each configured database. Codex shell access is not required for this connection.

Review provider documentation and grants with the DBA for the actual server version and policy.

## Diagnostics and troubleshooting

Run diagnostics at any time:

```powershell
& "$env:LOCALAPPDATA\Programs\DatabaseDdlMcp\DDLProvider.exe" doctor
```

`doctor` validates the JSON, provider names, credential references, connectivity and visible table metadata for every configured entry. It does not print connection strings or raw driver messages.

- **Configuration not found or invalid:** run `setup` and check the path printed in the error. `DATABASE_DDL_MCP_CONFIG` overrides the default path.
- **Credential not found:** rerun setup and update that database. Credentials are per Windows user and are not copied with JSON.
- **Connection test fails:** verify provider, server, database, VPN/network route and database permissions. Setup reports a safe error code without printing the connection string.
- **Object missing:** check exact spelling and qualification. SQL Server requires `schema.object`.
- **Definition unavailable:** ask the DBA to verify metadata permissions and whether the module is encrypted.
- **Chunk hash changed:** the object changed during retrieval; request it again and fetch chunks using the new hash.
- **Codex registration conflict:** inspect `codex mcp get database-ddl-mcp --json`; setup will not overwrite an entry that points to another command.

## Updates and uninstall

Updates are manual; the application does not check for or download updates in the background. Download the new installer from GitHub, verify its SHA-256, close Codex, and run it. The installer keeps the JSON and Credential Manager entries. If replacement or validation fails, it restores the previous application files. Future local configuration migrations must keep a backup; database schema migrations are not applicable because there is no catalog table.

The uninstaller removes the installed program, local JSON, credentials referenced by this application and its Codex MCP entry. It leaves other Codex MCP entries and unrelated Credential Manager items alone. If it cannot verify or remove its Codex entry, it leaves the JSON and credentials in place and asks whether to remove program files anyway. Close Codex before uninstalling.

## Build and tests

Requirements for development are the .NET 10 SDK, NSIS 3.13 for the installer, and Docker Desktop for integration tests.

```powershell
dotnet restore
dotnet build DDLProvider.csproj -c Release
dotnet test tests\DDLProvider.Tests\DDLProvider.Tests.csproj -c Release
.\scripts\smoke-stdio.ps1
.\tests\installer-smoke.ps1
```

Integration tests are skipped by default. With Docker Desktop running:

```powershell
$env:RUN_DB_INTEGRATION_TESTS = "1"
dotnet test tests\DDLProvider.Tests\DDLProvider.Tests.csproj -c Release
```

The tests use disposable MySQL and SQL Server containers and cover inventory, DDL, missing objects, insufficient permissions and unavailable definitions. `installer-smoke.ps1` runs a clean install, a deliberately failed update and rollback, a successful update, cancels the setup wizard before installation, and removes the isolated test install. It uses unique paths, registry keys, Start menu shortcuts and a temporary configuration file.

To build the self-contained Windows x64 installer, install NSIS 3.13 and run:

```powershell
.\scripts\build-release.ps1 -Version 1.0.0
```

The script publishes self-contained Windows x64 files, compiles the per-user installer with NSIS and writes a SHA-256 file for the installer. The NSIS installer uses the zlib compression module; its license notice is included in the installation. Releases are not Authenticode-signed.

## License

This project is licensed under Apache-2.0. See [LICENSE](LICENSE), [NOTICE](NOTICE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for project and dependency notices. The installer also includes release-specific notices and license files shipped with its direct and transitive .NET packages.
