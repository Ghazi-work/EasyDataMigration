using System.Globalization;
using System.Text;
using EasyDataMigration.Models;

namespace EasyDataMigration.Services;

public sealed class SqlGenerator
{
    public string GenerateCreateTableScript(TableInfo table)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"-- Auto-generated CREATE TABLE for {table.FullName}");
        sb.AppendLine($"CREATE TABLE {table.FullName} (");

        var columnDefs = new List<string>();

        foreach (var col in table.Columns.OrderBy(c => c.OrdinalPosition))
        {
            var parts = new List<string>();
            parts.Add($"[{col.Name}]");
            parts.Add(col.FullDataType);

            if (col.IsIdentity)
            {
                parts.Add("IDENTITY(1,1)");
            }

            if (!col.IsNullable && col.DefaultValue == null)
            {
                parts.Add("NOT NULL");
            }
            else
            {
                parts.Add("NULL");
            }

            if (col.DefaultValue != null)
            {
                parts.Add($"DEFAULT {col.DefaultValue}");
            }

            columnDefs.Add("    " + string.Join(" ", parts));
        }

        sb.AppendLine(string.Join(",\n", columnDefs));

        if (table.PrimaryKeyColumns.Count > 0)
        {
            var pkList = string.Join(", ", table.PrimaryKeyColumns.Select(pk => $"[{pk}]"));
            sb.AppendLine($"    CONSTRAINT [PK_{table.Name}] PRIMARY KEY CLUSTERED ({pkList})");
        }

        sb.Append(')');

        return sb.ToString();
    }

    public string GenerateInsertScript(TableInfo table, List<List<object?>> batch)
    {
        if (batch.Count == 0)
            return string.Empty;

        var insertCols = table.InsertColumns;
        var insertColNames = string.Join(", ", insertCols.Select(c => $"[{c}]"));

        var sb = new StringBuilder();
        sb.AppendLine($"INSERT INTO {table.FullName} ({insertColNames})");
        sb.AppendLine("VALUES");

        var valueRows = new List<string>();
        foreach (var row in batch)
        {
            var values = new List<string>();
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (table.ColumnsToExclude.Contains(table.Columns[i].Name, StringComparer.OrdinalIgnoreCase))
                    continue;

                values.Add(FormatValue(row[i], table.Columns[i]));
            }
            valueRows.Add("(" + string.Join(", ", values) + ")");
        }

        sb.Append(string.Join(",\n", valueRows));

        return sb.ToString();
    }

    public string GenerateInsertPreview(TableInfo table)
    {
        var insertCols = table.InsertColumns;
        var insertColNames = string.Join(", ", insertCols.Select(c => $"[{c}]"));
        return $"INSERT INTO {table.FullName} ({insertColNames})"
             + $"\nVALUES (/* {table.Columns.Count - table.ColumnsToExclude.Count} values per row */)";
    }

    private static string FormatValue(object? value, ColumnInfo column)
    {
        if (value is null or DBNull)
            return "NULL";

        var upperType = column.DataType.ToUpperInvariant();

        return upperType switch
        {
            "BIT" => Convert.ToBoolean(value) ? "1" : "0",

            "INT" or "BIGINT" or "SMALLINT" or "TINYINT" or
            "MONEY" or "SMALLMONEY" =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",

            "DECIMAL" or "NUMERIC" or "FLOAT" or "REAL" =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",

            "DATE" =>
                value is DateTime dt
                    ? $"'{dt:yyyy-MM-dd}'"
                    : $"'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'",

            "DATETIME" or "SMALLDATETIME" =>
                value is DateTime dt2
                    ? $"'{dt2:yyyy-MM-dd HH:mm:ss.fff}'"
                    : $"'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'",

            "DATETIME2" =>
                value is DateTime dt3
                    ? $"'{dt3:yyyy-MM-dd HH:mm:ss.fffffff}'"
                    : $"'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'",

            "DATETIMEOFFSET" =>
                value is DateTimeOffset dto
                    ? $"'{dto:yyyy-MM-dd HH:mm:ss.fffffff zzz}'"
                    : $"'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'",

            "TIME" =>
                value is TimeSpan ts
                    ? $"'{ts:hh\\:mm\\:ss\\.fffffff}'"
                    : $"'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'",

            "UNIQUEIDENTIFIER" =>
                $"'{value}'",

            "VARBINARY" or "BINARY" or "IMAGE" =>
                value is byte[] bytes
                    ? "0x" + Convert.ToHexString(bytes)
                    : "NULL",

            _ => $"N'{EscapeString(Convert.ToString(value, CultureInfo.InvariantCulture)!)}'"
        };
    }

    private static string EscapeString(string value)
    {
        return value.Replace("'", "''");
    }
}
