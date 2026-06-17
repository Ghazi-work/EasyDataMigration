using Microsoft.Data.SqlClient;
using EasyDataMigration.Models;

namespace EasyDataMigration.Services;

public sealed class MigrationService
{
    private const int MaxSqlParameters = 2000;

    private readonly string _destinationConnectionString;

    public MigrationService(string destinationConnectionString)
    {
        _destinationConnectionString = destinationConnectionString;
    }

    public async Task ExecuteCreateTableAsync(string createScript)
    {
        await using var conn = new SqlConnection(_destinationConnectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = createScript;
        cmd.CommandTimeout = 0;
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> ExecuteInsertBatchAsync(TableInfo table, List<List<object?>> batch)
    {
        if (batch.Count == 0) return 0;

        var insertCols = table.InsertColumns;
        var colList = string.Join(", ", insertCols.Select(c => $"[{c}]"));
        var maxRowsPerSubBatch = Math.Max(1, MaxSqlParameters / insertCols.Count);
        var totalInserted = 0;

        for (int offset = 0; offset < batch.Count; offset += maxRowsPerSubBatch)
        {
            var subBatch = batch.GetRange(offset, Math.Min(maxRowsPerSubBatch, batch.Count - offset));
            totalInserted += await ExecuteSubBatchAsync(table, subBatch, colList);
        }

        return totalInserted;
    }

    private async Task<int> ExecuteSubBatchAsync(
        TableInfo table, List<List<object?>> batch, string colList)
    {
        var paramPlaceholders = new List<string>();
        var parameters = new List<SqlParameter>();

        for (int rowIdx = 0; rowIdx < batch.Count; rowIdx++)
        {
            var rowParams = new List<string>();
            int paramIdx = 0;
            for (int colIdx = 0; colIdx < table.Columns.Count; colIdx++)
            {
                if (table.ColumnsToExclude.Contains(table.Columns[colIdx].Name, StringComparer.OrdinalIgnoreCase))
                    continue;

                var paramName = $"@p{rowIdx}_{paramIdx}";
                rowParams.Add(paramName);
                parameters.Add(new SqlParameter(paramName, batch[rowIdx][colIdx] ?? DBNull.Value));
                paramIdx++;
            }
            paramPlaceholders.Add("(" + string.Join(", ", rowParams) + ")");
        }

        var sql = $"INSERT INTO {table.FullName} ({colList}) VALUES {string.Join(", ", paramPlaceholders)}";

        await using var conn = new SqlConnection(_destinationConnectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        cmd.Parameters.AddRange(parameters.ToArray());

        return await cmd.ExecuteNonQueryAsync();
    }
}
