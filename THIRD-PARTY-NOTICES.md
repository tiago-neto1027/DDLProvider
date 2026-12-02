# Third-party dependency notices

The release build generates a version-specific inventory of all direct and transitive .NET packages from the restored dependency graph. It includes each package's license declaration and copies any bundled `LICENSE` or `THIRD-PARTY-NOTICES` files into the installer's `licenses` directory.

Direct runtime dependencies:

| Package | License | Project |
| --- | --- | --- |
| ModelContextProtocol 2.4.0 | Apache-2.0 | [modelcontextprotocol/csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk) |
| Microsoft.Extensions.Hosting 10.0.14 | MIT | [dotnet/runtime](https://github.com/dotnet/runtime) |
| Microsoft.Data.SqlClient 7.1.2 | MIT | [dotnet/SqlClient](https://github.com/dotnet/SqlClient) |
| MySqlConnector 2.6.2 | MIT | [mysql-net/MySqlConnector](https://github.com/mysql-net/MySqlConnector) |

The package versions and license declarations above describe the current source dependencies. The release artifact's generated inventory is authoritative for the exact versions and transitive packages included in that build.
