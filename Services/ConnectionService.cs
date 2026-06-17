using Microsoft.Data.SqlClient;

namespace EasyDataMigration.Services;

public sealed class ConnectionService
{
    public async Task<(bool success, string server, string database, string version)> TestConnectionAsync(string connectionString)
    {
        try
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT 
                    @@SERVERNAME AS ServerName,
                    DB_NAME()  AS DatabaseName,
                    @@VERSION  AS Version";

            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var server = reader.GetString(0);
                var database = reader.GetString(1);
                var version = reader.GetString(2);
                return (true, server, database, version);
            }

            return (false, string.Empty, string.Empty, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, string.Empty, ex.Message);
        }
    }

    public SqlConnection CreateConnection(string connectionString)
    {
        return new SqlConnection(connectionString);
    }
}
