using DatabaseDdlMcp.Data;
using DatabaseDdlMcp.Providers;
using MySqlConnector;
using Testcontainers.MySql;
using Testcontainers.MsSql;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DDLProvider.Tests;

public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_DB_INTEGRATION_TESTS"), "1", StringComparison.Ordinal))
        {
            Skip = "Set RUN_DB_INTEGRATION_TESTS=1 and start Docker Desktop to run database integration tests.";
        }
    }
}

public sealed class ProviderIntegrationTests
{
    [DockerFact]
    public async Task MySqlReturnsNativeCreateDefinitionsAndExactNames()
    {
        await using var mysql = new MySqlBuilder("mysql:8.4")
            .WithDatabase("ddl_test")
            .WithUsername("root")
            .WithPassword("VeryStrongTest!123")
            .Build();
        await mysql.StartAsync();

        await using (var connection = new MySqlConnection(mysql.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new MySqlCommand("""
                CREATE TABLE ddl_test_table (id INT NOT NULL PRIMARY KEY, label VARCHAR(40) NOT NULL DEFAULT 'x');
                CREATE PROCEDURE ddl_test_procedure() SELECT 1;
                CREATE FUNCTION ddl_test_function(value_in INT) RETURNS INT DETERMINISTIC RETURN value_in + 1;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var provider = new MySqlProvider();
        var tables = await provider.ListObjectsAsync(mysql.GetConnectionString(), DatabaseObjectKind.Table, CancellationToken.None);
        var procedures = await provider.ListObjectsAsync(mysql.GetConnectionString(), DatabaseObjectKind.Procedure, CancellationToken.None);
        var functions = await provider.ListObjectsAsync(mysql.GetConnectionString(), DatabaseObjectKind.Function, CancellationToken.None);

        Assert.Contains("ddl_test_table", tables);
        Assert.Contains("ddl_test_procedure", procedures);
        Assert.Contains("ddl_test_function", functions);
        Assert.Contains("CREATE TABLE", await provider.GetObjectDdlAsync(mysql.GetConnectionString(), DatabaseObjectKind.Table, "ddl_test_table", CancellationToken.None));
        Assert.Contains("CREATE DEFINER", await provider.GetObjectDdlAsync(mysql.GetConnectionString(), DatabaseObjectKind.Procedure, "ddl_test_procedure", CancellationToken.None));
        Assert.Contains("CREATE DEFINER", await provider.GetObjectDdlAsync(mysql.GetConnectionString(), DatabaseObjectKind.Function, "ddl_test_function", CancellationToken.None));
        Assert.DoesNotContain("ddl_test_table_extra", tables);

        await using (var admin = new MySqlConnection(mysql.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var command = new MySqlCommand("CREATE USER 'ddl_denied'@'%' IDENTIFIED BY 'VeryStrongTest!456'", admin);
            await command.ExecuteNonQueryAsync();
        }

        var deniedBuilder = new MySqlConnectionStringBuilder(mysql.GetConnectionString())
        {
            UserID = "ddl_denied",
            Password = "VeryStrongTest!456"
        };
        await Assert.ThrowsAsync<MySqlException>(() =>
            provider.GetObjectDdlAsync(deniedBuilder.ConnectionString, DatabaseObjectKind.Table, "ddl_test_table", CancellationToken.None));
    }

    [DockerFact]
    public async Task SqlServerScriptsTablesWithConstraintsIndexesAndModuleDefinitions()
    {
        await using var sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithPassword("VeryStrongTest!123")
            .Build();
        await sqlServer.StartAsync();

        await using (var connection = new SqlConnection(sqlServer.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                CREATE DATABASE DdlProviderTest;
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var builder = new SqlConnectionStringBuilder(sqlServer.GetConnectionString()) { InitialCatalog = "DdlProviderTest" };
        await using (var connection = new SqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync();
            await using (var createSchema = new SqlCommand("CREATE SCHEMA app;", connection))
            {
                await createSchema.ExecuteNonQueryAsync();
            }

            await using var command = new SqlCommand("""
                CREATE TABLE app.Parent (Id int NOT NULL CONSTRAINT PK_Parent PRIMARY KEY);
                CREATE TABLE app.Child
                (
                    Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Child PRIMARY KEY,
                    ParentId int NOT NULL,
                    Label nvarchar(40) NOT NULL CONSTRAINT DF_Child_Label DEFAULT N'x',
                    CONSTRAINT FK_Child_Parent FOREIGN KEY (ParentId) REFERENCES app.Parent(Id),
                    CONSTRAINT CK_Child_Label CHECK (LEN(Label)>0)
                );
                CREATE INDEX IX_Child_Label ON app.Child(Label);
                CREATE TABLE app.Untrusted (Id int NOT NULL, ParentId int NULL);
                ALTER TABLE app.Untrusted WITH NOCHECK ADD CONSTRAINT CK_Untrusted_Id CHECK (Id >= 0);
                ALTER TABLE app.Untrusted NOCHECK CONSTRAINT CK_Untrusted_Id;
                ALTER TABLE app.Untrusted WITH NOCHECK ADD CONSTRAINT FK_Untrusted_Parent FOREIGN KEY (ParentId) REFERENCES app.Parent(Id);
                CREATE INDEX IX_Untrusted_Parent ON app.Untrusted(ParentId);
                ALTER INDEX IX_Untrusted_Parent ON app.Untrusted DISABLE;
                CREATE TABLE app.SpecialIndex (Id int NOT NULL);
                CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_SpecialIndex ON app.SpecialIndex(Id);
                EXEC('CREATE SCHEMA [ops.v2]');
                CREATE TABLE [ops.v2].[Order.Closed] (Id int NOT NULL);
                EXEC('CREATE PROCEDURE app.GetChild AS SELECT Id, Label FROM app.Child');
                EXEC('CREATE FUNCTION app.CountChild() RETURNS int AS BEGIN RETURN (SELECT COUNT(*) FROM app.Child); END');
                EXEC('CREATE PROCEDURE app.HiddenProcedure WITH ENCRYPTION AS SELECT 1');
                """, connection);
            await command.ExecuteNonQueryAsync();
        }

        var provider = new SqlServerProvider();
        var tables = await provider.ListObjectsAsync(builder.ConnectionString, DatabaseObjectKind.Table, CancellationToken.None);
        var procedures = await provider.ListObjectsAsync(builder.ConnectionString, DatabaseObjectKind.Procedure, CancellationToken.None);
        var functions = await provider.ListObjectsAsync(builder.ConnectionString, DatabaseObjectKind.Function, CancellationToken.None);

        Assert.Contains("app.Child", tables);
        Assert.Contains("app.Untrusted", tables);
        Assert.Contains("[ops.v2].[Order.Closed]", tables);
        Assert.Contains("app.GetChild", procedures);
        Assert.Contains("app.HiddenProcedure", procedures);
        Assert.Contains("app.CountChild", functions);
        var ddl = await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Table, "app.Child", CancellationToken.None);
        Assert.Contains("IDENTITY(1,1)", ddl);
        Assert.Contains("FOREIGN KEY", ddl);
        Assert.Contains("CHECK", ddl);
        Assert.Contains("CREATE NONCLUSTERED INDEX", ddl);
        var untrustedDdl = await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Table, "app.Untrusted", CancellationToken.None);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Untrusted_Id] CHECK", untrustedDdl);
        Assert.Contains("NOCHECK CONSTRAINT [CK_Untrusted_Id]", untrustedDdl);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [FK_Untrusted_Parent] FOREIGN KEY", untrustedDdl);
        Assert.Contains("ALTER INDEX [IX_Untrusted_Parent] ON [app].[Untrusted] DISABLE", untrustedDdl);
        var dottedNameDdl = await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Table, "[ops.v2].[Order.Closed]", CancellationToken.None);
        Assert.Contains("CREATE TABLE [ops.v2].[Order.Closed]", dottedNameDdl);
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Table, "app.SpecialIndex", CancellationToken.None));
        Assert.Contains("CREATE PROCEDURE app.GetChild", await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Procedure, "app.GetChild", CancellationToken.None));
        Assert.Contains("CREATE FUNCTION app.CountChild", await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Function, "app.CountChild", CancellationToken.None));
        Assert.Null(await provider.GetObjectDdlAsync(builder.ConnectionString, DatabaseObjectKind.Procedure, "app.HiddenProcedure", CancellationToken.None));

        await using (var admin = new SqlConnection(sqlServer.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var command = new SqlCommand("CREATE LOGIN [DdlLimited] WITH PASSWORD=N'VeryStrongTest!456'; USE [DdlProviderTest]; CREATE USER [DdlLimited] FOR LOGIN [DdlLimited]; GRANT EXECUTE ON OBJECT::app.GetChild TO [DdlLimited];", admin);
            await command.ExecuteNonQueryAsync();
        }
        var limitedBuilder = new SqlConnectionStringBuilder(builder.ConnectionString)
        {
            UserID = "DdlLimited",
            Password = "VeryStrongTest!456",
            TrustServerCertificate = true
        };
        var limitedTables = await provider.ListObjectsAsync(limitedBuilder.ConnectionString, DatabaseObjectKind.Table, CancellationToken.None);
        Assert.DoesNotContain("app.Child", limitedTables);
        var limitedProcedures = await provider.ListObjectsAsync(limitedBuilder.ConnectionString, DatabaseObjectKind.Procedure, CancellationToken.None);
        Assert.Contains("app.GetChild", limitedProcedures);
        Assert.Null(await provider.GetObjectDdlAsync(limitedBuilder.ConnectionString, DatabaseObjectKind.Procedure, "app.GetChild", CancellationToken.None));
    }
}



