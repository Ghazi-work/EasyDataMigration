namespace EasyDataMigration.Models;

public sealed class TableInfo
{
    public string Schema { get; init; } = "dbo";
    public string Name { get; init; } = string.Empty;
    public string FullName => $"[{Schema}].[{Name}]";
    public long RowCount { get; set; }
    public List<ColumnInfo> Columns { get; init; } = [];
    public List<string> PrimaryKeyColumns { get; init; } = [];
    public List<string> IdentityColumns { get; init; } = [];
    public List<string> ColumnsToExclude => PrimaryKeyColumns.Union(IdentityColumns).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public List<string> InsertColumns => Columns
        .Select(c => c.Name)
        .Except(ColumnsToExclude, StringComparer.OrdinalIgnoreCase)
        .ToList();
    public long RowsMigrated { get; set; }
}
