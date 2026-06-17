namespace EasyDataMigration.Models;

public sealed class MigrationResult
{
    public string TableName { get; init; } = string.Empty;
    public long TotalRows { get; init; }
    public long RowsMigrated { get; set; }
    public long RowsFailed { get; set; }
    public bool Success => RowsFailed == 0;
    public List<string> Errors { get; init; } = [];
}
