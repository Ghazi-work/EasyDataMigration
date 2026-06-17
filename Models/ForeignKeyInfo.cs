namespace EasyDataMigration.Models;

public sealed record ForeignKeyInfo(
    string ConstraintName,
    string FkSchema,
    string FkTable,
    string FkColumn,
    string ReferencedSchema,
    string ReferencedTable,
    string ReferencedColumn)
{
    public string FkFullName => $"[{FkSchema}].[{FkTable}]";
    public string ReferencedFullName => $"[{ReferencedSchema}].[{ReferencedTable}]";

    public bool ReferencesTable(string schema, string table) =>
        ReferencedSchema.Equals(schema, StringComparison.OrdinalIgnoreCase) &&
        ReferencedTable.Equals(table, StringComparison.OrdinalIgnoreCase);

    public bool IsOnTable(string schema, string table) =>
        FkSchema.Equals(schema, StringComparison.OrdinalIgnoreCase) &&
        FkTable.Equals(table, StringComparison.OrdinalIgnoreCase);
}
