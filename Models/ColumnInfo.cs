namespace EasyDataMigration.Models;

public sealed class ColumnInfo
{
    public string Name { get; init; } = string.Empty;
    public string DataType { get; init; } = string.Empty;
    public int MaxLength { get; init; }
    public int Precision { get; init; }
    public int Scale { get; init; }
    public bool IsNullable { get; init; }
    public string? DefaultValue { get; init; }
    public bool IsIdentity { get; init; }
    public bool IsPrimaryKey { get; init; }
    public int OrdinalPosition { get; init; }

    public string FullDataType
    {
        get
        {
            var upper = DataType.ToUpperInvariant();
            return upper switch
            {
                "VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR" =>
                    MaxLength == -1 ? $"{DataType}(MAX)" : $"{DataType}({MaxLength})",
                "VARBINARY" or "BINARY" =>
                    MaxLength == -1 ? $"{DataType}(MAX)" : $"{DataType}({MaxLength})",
                "DECIMAL" or "NUMERIC" =>
                    $"{DataType}({Precision},{Scale})",
                "DATETIME2" or "DATETIMEOFFSET" or "TIME" =>
                    $"{DataType}({Scale})",
                _ => DataType
            };
        }
    }
}
