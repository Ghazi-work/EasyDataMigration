using Microsoft.Data.SqlClient;
using EasyDataMigration.Models;

namespace EasyDataMigration.Services;

public sealed class SchemaService
{
    private readonly string _connectionString;

    public SchemaService(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<List<TableInfo>> DiscoverTablesAsync()
    {
        var tables = new List<TableInfo>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 
                s.[name] AS [SchemaName],
                t.[name] AS [TableName],
                ISNULL(SUM(p.[rows]), 0) AS [RowCount]
            FROM sys.tables t
            INNER JOIN sys.schemas s ON s.[schema_id] = t.[schema_id]
            LEFT JOIN sys.partitions p 
                ON p.[object_id] = t.[object_id] AND p.[index_id] IN (0, 1)
            WHERE t.[is_ms_shipped] = 0
            GROUP BY s.[name], t.[name]
            ORDER BY s.[name], t.[name]";

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(new TableInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                RowCount = reader.GetInt64(2)
            });
        }

        return tables;
    }

    public async Task<TableInfo> DiscoverTableDetailsAsync(string schema, string tableName)
    {
        var columns = await DiscoverColumnsAsync(schema, tableName);
        var pkColumns = await DiscoverPrimaryKeysAsync(schema, tableName);
        var identityColumns = columns.Where(c => c.IsIdentity).Select(c => c.Name).ToList();

        var table = new TableInfo
        {
            Schema = schema,
            Name = tableName,
            Columns = columns,
            PrimaryKeyColumns = pkColumns,
            IdentityColumns = identityColumns
        };

        table.RowCount = await GetRowCountAsync(schema, tableName);
        return table;
    }

    private async Task<List<ColumnInfo>> DiscoverColumnsAsync(string schema, string tableName)
    {
        var columns = new List<ColumnInfo>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 
                c.name,
                t.name AS DataType,
                c.max_length,
                c.precision,
                c.scale,
                c.is_nullable,
                dc.definition AS DefaultValue,
                c.is_identity,
                c.column_id
            FROM sys.columns c
            INNER JOIN sys.types t ON c.system_type_id = t.user_type_id
            LEFT JOIN sys.default_constraints dc 
                ON dc.parent_object_id = c.object_id 
                AND dc.parent_column_id = c.column_id
            WHERE c.object_id = OBJECT_ID(@TableName)
            ORDER BY c.column_id";

        cmd.Parameters.AddWithValue("@TableName", $"[{schema}].[{tableName}]");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(new ColumnInfo
            {
                Name = reader.GetString(0),
                DataType = reader.GetString(1),
                MaxLength = reader.GetInt16(2),
                Precision = reader.GetByte(3),
                Scale = reader.GetByte(4),
                IsNullable = reader.GetBoolean(5),
                DefaultValue = reader.IsDBNull(6) ? null : reader.GetString(6),
                IsIdentity = reader.GetBoolean(7),
                OrdinalPosition = reader.GetInt32(8)
            });
        }

        return columns;
    }

    private async Task<List<string>> DiscoverPrimaryKeysAsync(string schema, string tableName)
    {
        var pkColumns = new List<string>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.name
            FROM sys.indexes i
            INNER JOIN sys.index_columns ic ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            INNER JOIN sys.columns c ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            WHERE i.is_primary_key = 1
              AND i.object_id = OBJECT_ID(@TableName)
            ORDER BY ic.key_ordinal";

        cmd.Parameters.AddWithValue("@TableName", $"[{schema}].[{tableName}]");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            pkColumns.Add(reader.GetString(0));
        }

        return pkColumns;
    }

    public async Task<long> GetRowCountAsync(string schema, string tableName)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(*) FROM [{schema}].[{tableName}]";

        var result = await cmd.ExecuteScalarAsync();
        return result is long count ? count : 0;
    }

    public async Task<bool> TableExistsAsync(string schema, string tableName)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT COUNT(*) 
            FROM sys.tables t
            INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @Schema AND t.name = @Table";

        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", tableName);

        var result = await cmd.ExecuteScalarAsync();
        return result is int count && count > 0;
    }

    public async Task<List<string>> GetColumnNamesAsync(string schema, string tableName)
    {
        var columns = new List<string>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.name 
            FROM sys.columns c
            WHERE c.object_id = OBJECT_ID(@TableName)
            ORDER BY c.column_id";

        cmd.Parameters.AddWithValue("@TableName", $"[{schema}].[{tableName}]");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    public async IAsyncEnumerable<List<List<object?>>> ReadDataBatchAsync(
        TableInfo table, int batchSize)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        var selectCols = string.Join(", ", table.Columns.Select(c => $"[{c.Name}]"));
        cmd.CommandText = $"SELECT {selectCols} FROM {table.FullName}";
        cmd.CommandTimeout = 0;

        await using var reader = await cmd.ExecuteReaderAsync();
        var batch = new List<List<object?>>(batchSize);

        while (await reader.ReadAsync())
        {
            var row = new List<object?>(table.Columns.Count);
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var val = reader.IsDBNull(i) ? null : reader.GetValue(i);
                row.Add(val);
            }
            batch.Add(row);

            if (batch.Count >= batchSize)
            {
                yield return batch;
                batch = new List<List<object?>>(batchSize);
            }
        }

        if (batch.Count > 0)
            yield return batch;
    }

    public async Task<List<ForeignKeyInfo>> DiscoverForeignKeysAsync()
    {
        var fks = new List<ForeignKeyInfo>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT 
                fk.[name] AS ConstraintName,
                s1.[name] AS FkSchema,
                t1.[name] AS FkTable,
                c1.[name] AS FkColumn,
                s2.[name] AS ReferencedSchema,
                t2.[name] AS ReferencedTable,
                c2.[name] AS ReferencedColumn
            FROM sys.foreign_keys fk
            INNER JOIN sys.foreign_key_columns fkc ON fk.[object_id] = fkc.[constraint_object_id]
            INNER JOIN sys.tables t1 ON fk.[parent_object_id] = t1.[object_id]
            INNER JOIN sys.schemas s1 ON t1.[schema_id] = s1.[schema_id]
            INNER JOIN sys.columns c1 ON fkc.[parent_object_id] = c1.[object_id] AND fkc.[parent_column_id] = c1.[column_id]
            INNER JOIN sys.tables t2 ON fk.[referenced_object_id] = t2.[object_id]
            INNER JOIN sys.schemas s2 ON t2.[schema_id] = s2.[schema_id]
            INNER JOIN sys.columns c2 ON fkc.[referenced_object_id] = c2.[object_id] AND fkc.[referenced_column_id] = c2.[column_id]
            ORDER BY s1.[name], t1.[name]";

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            fks.Add(new ForeignKeyInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6)));
        }

        return fks;
    }
}
