param(
    [string]$ServerPath = (Join-Path $PSScriptRoot "..\bin\Release\net10.0\DDLProvider.dll")
)

$ErrorActionPreference = "Stop"
$serverPath = (Resolve-Path -LiteralPath $ServerPath).Path
$configPath = Join-Path ([System.IO.Path]::GetTempPath()) ("database-ddl-mcp-smoke-" + [guid]::NewGuid().ToString("N") + ".json")
Set-Content -LiteralPath $configPath -Encoding utf8 -Value '{"Databases":[]}'

$isAssembly = [System.IO.Path]::GetExtension($serverPath).Equals(".dll", [System.StringComparison]::OrdinalIgnoreCase)
$startInfo = if ($isAssembly) { [System.Diagnostics.ProcessStartInfo]::new("dotnet") } else { [System.Diagnostics.ProcessStartInfo]::new($serverPath) }
if ($isAssembly) { $startInfo.Arguments = '"' + $serverPath + '"' }
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.EnvironmentVariables["DATABASE_DDL_MCP_CONFIG"] = $configPath

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $startInfo

function Send-Message([object]$Message) {
    $json = ConvertTo-Json -InputObject $Message -Depth 20 -Compress
    $process.StandardInput.WriteLine($json)
    $process.StandardInput.Flush()
}

function Read-Message([int]$TimeoutSeconds = 10) {
    $readTask = $process.StandardOutput.ReadLineAsync()
    if (-not $readTask.Wait([TimeSpan]::FromSeconds($TimeoutSeconds))) {
        throw "Timed out waiting for MCP STDIO response."
    }

    $line = $readTask.Result
    if ([string]::IsNullOrWhiteSpace($line)) {
        throw "MCP STDIO process ended without a response. Exit code: $($process.ExitCode)"
    }

    return $line | ConvertFrom-Json
}

try {
    if (-not $process.Start()) { throw "Could not start MCP process." }

    Send-Message @{
        jsonrpc = "2.0"
        id = 1
        method = "initialize"
        params = @{ protocolVersion = "2025-03-26"; capabilities = @{}; clientInfo = @{ name = "database-ddl-mcp-smoke"; version = "1.0" } }
    }
    $initialize = Read-Message
    if ($initialize.id -ne 1 -or $initialize.error) { throw "MCP initialize failed." }

    Send-Message @{ jsonrpc = "2.0"; method = "notifications/initialized" }
    Send-Message @{ jsonrpc = "2.0"; id = 2; method = "tools/list"; params = @{} }
    $toolsResponse = Read-Message
    if ($toolsResponse.id -ne 2 -or $toolsResponse.error) { throw "tools/list failed." }

    $expected = @("show_providers", "show_databases", "show_tables", "show_procedures", "show_functions", "get_ddl_chunk")
    $actual = @($toolsResponse.result.tools | ForEach-Object { $_.name })
    foreach ($name in $expected) {
        if ($name -notin $actual) { throw "Expected MCP tool '$name' was not advertised." }
    }
    if ($actual.Count -ne $expected.Count) { throw "Expected six tools, found $($actual.Count): $($actual -join ', ')." }

    $toolMap = @{}
    foreach ($tool in $toolsResponse.result.tools) { $toolMap[$tool.name] = $tool }
    foreach ($name in @("show_tables", "show_procedures", "show_functions")) {
        $schema = $toolMap[$name].inputSchema
        if (-not $schema.properties.databaseId -or -not $schema.properties.names) { throw "Tool '$name' is missing required properties." }
        if (@($schema.required) -notcontains "databaseId" -or @($schema.required) -contains "names") { throw "Tool '$name' must require databaseId and leave names optional." }
    }
    if (@($toolMap["show_databases"].inputSchema.properties.PSObject.Properties).Count -gt 0) { throw "show_databases unexpectedly accepts parameters." }
    foreach ($parameter in @("databaseId", "objectType", "name", "chunkIndex", "expectedHash")) {
        if (-not $toolMap["get_ddl_chunk"].inputSchema.properties.$parameter) { throw "get_ddl_chunk is missing '$parameter'." }
    }

    Send-Message @{ jsonrpc = "2.0"; id = 3; method = "tools/call"; params = @{ name = "show_providers"; arguments = @{} } }
    $providerResponse = Read-Message
    if ($providerResponse.id -ne 3 -or $providerResponse.error -or $providerResponse.result.isError) { throw "show_providers call failed." }
    $providerPayload = ($providerResponse.result.content | ForEach-Object { $_.text }) -join "`n"
    if ($providerPayload -notmatch 'mysql' -or $providerPayload -notmatch 'sqlserver') { throw "show_providers did not list both built-in providers." }

    Send-Message @{ jsonrpc = "2.0"; id = 4; method = "tools/call"; params = @{ name = "show_databases"; arguments = @{} } }
    $databaseResponse = Read-Message
    if ($databaseResponse.id -ne 4 -or $databaseResponse.error -or $databaseResponse.result.isError) { throw "show_databases call failed." }
    $databasePayload = ($databaseResponse.result.content | ForEach-Object { $_.text }) -join "`n"
    if ($databasePayload -notmatch '"Data":\[\]') { throw "show_databases did not return an empty configured database list." }

    $toolCalls = @(
        @{ Name = "show_tables"; Arguments = @{ databaseId = "missing-smoke-database"; names = @("users") } },
        @{ Name = "show_procedures"; Arguments = @{ databaseId = "missing-smoke-database"; names = @("get_user") } },
        @{ Name = "show_functions"; Arguments = @{ databaseId = "missing-smoke-database"; names = @("user_count") } },
        @{ Name = "get_ddl_chunk"; Arguments = @{ databaseId = "missing-smoke-database"; objectType = "procedure"; name = "get_user"; chunkIndex = 0; expectedHash = ("0" * 64) } }
    )
    $requestId = 5
    foreach ($toolCall in $toolCalls) {
        Send-Message @{ jsonrpc = "2.0"; id = $requestId; method = "tools/call"; params = @{ name = $toolCall.Name; arguments = $toolCall.Arguments } }
        $toolResponse = Read-Message
        if ($toolResponse.id -ne $requestId -or $toolResponse.error -or -not $toolResponse.result) { throw "Tool '$($toolCall.Name)' returned a protocol error." }
        $toolPayload = ($toolResponse.result.content | ForEach-Object { $_.text }) -join "`n"
        if ([string]::IsNullOrWhiteSpace($toolPayload) -or $toolPayload -notmatch 'not configured') { throw "Tool '$($toolCall.Name)' returned an unexpected response for an unknown database ID." }
        if ($toolPayload -match "Password=|User Id=|Server=") { throw "Tool '$($toolCall.Name)' response exposed connection-string data." }
        $requestId++
    }

    $process.StandardInput.Close()
    if (-not $process.WaitForExit(10000)) { throw "MCP process did not stop after STDIO input was closed." }
    $stderr = $process.StandardError.ReadToEnd()
    if ($stderr -match "Password=|User Id=|Server=") { throw "The MCP stderr log contained connection-string data." }

    Write-Output "STDIO smoke test passed: handshake, six tools, schemas, provider inventory and local database configuration."
}
finally {
    if (-not $process.HasExited) {
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(5000)) { $process.Kill($true) }
    }
    $process.Dispose()
    Remove-Item -LiteralPath $configPath -Force -ErrorAction SilentlyContinue
}
