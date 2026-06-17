using Microsoft.Extensions.Configuration;
using Spectre.Console;
using EasyDataMigration.Models;
using EasyDataMigration.Services;

// ── Load configuration ──────────────────────────────────────────────
var config = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.Development.json", optional: true)
    .Build();

var sourceConnStr = BuildConnectionString(config.GetSection("Source"))
    ?? throw new InvalidOperationException("Source connection not configured. Provide either ConnectionString or Server/Database/User ID/Password in appsettings.json.");
var destConnStr = BuildConnectionString(config.GetSection("Destination"))
    ?? throw new InvalidOperationException("Destination connection not configured. Provide either ConnectionString or Server/Database/User ID/Password in appsettings.json.");

if (args.Length > 0 && args[0].Equals("--test", StringComparison.OrdinalIgnoreCase))
    return await RunTestMigrationAsync(sourceConnStr, destConnStr);

return await RunMigrationAsync(sourceConnStr, destConnStr);


static string? BuildConnectionString(IConfigurationSection section)
{
    var raw = section["ConnectionString"];
    if (!string.IsNullOrWhiteSpace(raw))
        return raw;

    var server = section["Server"];
    var database = section["Database"];
    var userId = section["User ID"];
    var password = section["Password"];

    if (string.IsNullOrWhiteSpace(server) ||
        string.IsNullOrWhiteSpace(database) ||
        string.IsNullOrWhiteSpace(userId) ||
        string.IsNullOrWhiteSpace(password))
    {
        return null;
    }

    return $"Data Source=tcp:{server},1433;"
         + $"Initial Catalog={database};"
         + $"Persist Security Info=True;"
         + $"User ID={userId};"
         + $"Password={password};"
         + "Pooling=False;"
         + "MultipleActiveResultSets=False;"
         + "Encrypt=False;"
         + "TrustServerCertificate=True;"
         + "Application Name=\"EasyDataMigration\";"
         + "Command Timeout=0";
}

static string EscapeMarkup(string text)
{
    // Spectre.Console uses [[ to produce a literal [
    return text.Replace("[", "[[").Replace("]", "]]");
}

static List<TableInfo> SortByDependencies(
    List<TableInfo> tables,
    List<ForeignKeyInfo> allFks)
{
    if (tables.Count <= 1) return [..tables];

    var selectedNames = new HashSet<string>(
        tables.Select(t => t.FullName), StringComparer.OrdinalIgnoreCase);

    var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    foreach (var t in tables)
    {
        graph[t.FullName] = [];
        inDegree[t.FullName] = 0;
    }

    foreach (var fk in allFks)
    {
        if (!selectedNames.Contains(fk.FkFullName))
            continue;
        if (!selectedNames.Contains(fk.ReferencedFullName))
            continue;

        graph[fk.ReferencedFullName].Add(fk.FkFullName);
        inDegree[fk.FkFullName] = inDegree.GetValueOrDefault(fk.FkFullName) + 1;
    }

    var sorted = new List<TableInfo>();
    var queue = new Queue<string>(
        tables.Where(t => inDegree.GetValueOrDefault(t.FullName) == 0)
              .Select(t => t.FullName));

    var lookup = tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);

    while (queue.Count > 0)
    {
        var name = queue.Dequeue();
        sorted.Add(lookup[name]);

        foreach (var neighbor in graph[name])
        {
            inDegree[neighbor]--;
            if (inDegree[neighbor] == 0)
                queue.Enqueue(neighbor);
        }
    }

    // If cycle detected, fall back to original order
    if (sorted.Count < tables.Count)
        return tables;

    return sorted;
}

static HashSet<string> FindMissingReferencedTables(
    List<TableInfo> selectedTables,
    List<ForeignKeyInfo> allFks)
{
    var selectedNames = new HashSet<string>(
        selectedTables.Select(t => t.FullName), StringComparer.OrdinalIgnoreCase);

    var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var fk in allFks)
    {
        if (selectedNames.Contains(fk.FkFullName) &&
            !selectedNames.Contains(fk.ReferencedFullName))
        {
            missing.Add(fk.ReferencedFullName);
        }
    }

    return missing;
}


static async Task<int> RunMigrationAsync(string sourceConnStr, string destConnStr)
{
    var connectionService = new ConnectionService();

    // ── Step 1: Display banner ──────────────────────────────────────────
    AnsiConsole.Write(new FigletText("EasyDataMigration").Color(Color.Cyan1));
    AnsiConsole.MarkupLine("[grey]Testing connections and extracting database information...[/]");
    AnsiConsole.WriteLine();

    // ── Step 2: Test connections ────────────────────────────────────────
    var (srcOk, srcServer, srcDb, srcVersion) = await connectionService.TestConnectionAsync(sourceConnStr);
    var (dstOk, dstServer, dstDb, dstVersion) = await connectionService.TestConnectionAsync(destConnStr);

    if (!srcOk)
    {
        AnsiConsole.MarkupLine($"[red]Source connection FAILED:[/] {srcVersion}");
        return 1;
    }

    if (!dstOk)
    {
        AnsiConsole.MarkupLine($"[red]Destination connection FAILED:[/] {dstVersion}");
        return 1;
    }

    // ── Step 3: Display connection info & confirm ───────────────────────
    var srcShortVersion = srcVersion.Split('\n')[0].Trim();
    var dstShortVersion = dstVersion.Split('\n')[0].Trim();

    var connTable = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn(new TableColumn("[bold]Role[/]").Centered())
        .AddColumn(new TableColumn("[bold]Server[/]"))
        .AddColumn(new TableColumn("[bold]Database[/]"))
        .AddColumn(new TableColumn("[bold]Version[/]"));

    connTable.AddRow(
        "[bold cyan]Source[/]",
        srcServer,
        srcDb,
        srcShortVersion.Length > 60 ? srcShortVersion[..60] : srcShortVersion
    );
    connTable.AddRow(
        "[bold yellow]Destination[/]",
        dstServer,
        dstDb,
        dstShortVersion.Length > 60 ? dstShortVersion[..60] : dstShortVersion
    );

    AnsiConsole.Write(connTable);
    AnsiConsole.WriteLine();

    var proceed = AnsiConsole.Confirm(
        "[bold]Source → Destination. Proceed with migration?[/]",
        true);

    if (!proceed)
    {
        AnsiConsole.MarkupLine("[grey]Cancelled.[/]");
        return 0;
    }

    // ── Step 4: Discover source tables ──────────────────────────────────
    var sourceSchema = new SchemaService(sourceConnStr);
    var destSchema = new SchemaService(destConnStr);

    var allTables = await sourceSchema.DiscoverTablesAsync();

    if (allTables.Count == 0)
    {
        AnsiConsole.MarkupLine("[yellow]No user tables found in source database.[/]");
        return 0;
    }

    AnsiConsole.MarkupLine($"[green]✓ Found {allTables.Count} table(s) in source.[/]");
    AnsiConsole.WriteLine();

    // ── Discover foreign keys ────────────────────────────────────────────
    var allFks = await sourceSchema.DiscoverForeignKeysAsync();
    AnsiConsole.MarkupLine($"[grey]✓ Discovered {allFks.Count} foreign key relationship(s).[/]");
    AnsiConsole.WriteLine();

    // ── Step 5: Select tables to migrate ────────────────────────────────
    var tableChoices = allTables
        .Select(t => $"{EscapeMarkup(t.FullName)}  [grey]({t.RowCount:N0} rows)[/]")
        .ToList();

    var selectedIndices = AnsiConsole.Prompt(
        new MultiSelectionPrompt<string>()
            .Title("[bold]Select tables to migrate[/] (Space to select, Enter to confirm)")
            .PageSize(20)
            .Required(false)
            .MoreChoicesText("[grey]Scroll for more...[/]")
            .InstructionsText("[grey](Space = select | Enter = done)[/]")
            .AddChoices(tableChoices));

    if (selectedIndices.Count == 0)
    {
        AnsiConsole.MarkupLine("[grey]No tables selected. Exiting.[/]");
        return 0;
    }

    var selectedTables = allTables
        .Where(t => selectedIndices.Contains($"{EscapeMarkup(t.FullName)}  [grey]({t.RowCount:N0} rows)[/]"))
        .ToList();

    AnsiConsole.MarkupLine($"\n[bold]Selected {selectedTables.Count} table(s):[/]");
    foreach (var st in selectedTables)
        AnsiConsole.MarkupLine($"  • {EscapeMarkup(st.FullName)} [grey]({st.RowCount:N0} rows)[/]");
    AnsiConsole.WriteLine();

    // ── Check FK dependencies ───────────────────────────────────────────
    var missingRefs = FindMissingReferencedTables(selectedTables, allFks);
    if (missingRefs.Count > 0)
    {
        AnsiConsole.MarkupLine("[yellow bold]Warning:[/] selected tables have foreign keys referencing " +
            $"tables NOT in your selection:");
        foreach (var mr in missingRefs)
            AnsiConsole.MarkupLine($"  [yellow]• {EscapeMarkup(mr)}[/]");
        AnsiConsole.MarkupLine("[grey]Rows with missing FK data in destination will fail to insert.[/]");

        var includeNow = AnsiConsole.Confirm(
            "Include these referenced tables in the migration?", true);
        if (includeNow)
        {
            var extraTables = allTables
                .Where(t => missingRefs.Contains(t.FullName))
                .ToList();
            selectedTables = selectedTables.Concat(extraTables).Distinct().ToList();
            AnsiConsole.MarkupLine($"[green]  Added {extraTables.Count} referenced table(s).[/]");
        }
    }

    // Sort by dependency: referenced tables first, FK tables last
    selectedTables = SortByDependencies(selectedTables, allFks);

    // ── Step 6: Analyze each table (columns, PK, identity) ──────────────
    var detailedTables = new List<TableInfo>();

    foreach (var tbl in selectedTables)
    {
        var detail = await sourceSchema.DiscoverTableDetailsAsync(tbl.Schema, tbl.Name);

        var pkDisplay = detail.PrimaryKeyColumns.Count > 0
            ? string.Join(", ", detail.PrimaryKeyColumns)
            : "[red]NONE[/]";
        var idDisplay = detail.IdentityColumns.Count > 0
            ? string.Join(", ", detail.IdentityColumns)
            : "[grey]none[/]";

        AnsiConsole.MarkupLine($"\n[bold cyan]{EscapeMarkup(detail.FullName)}[/]");
        AnsiConsole.MarkupLine($"  Columns: {detail.Columns.Count} | PK: {pkDisplay} | Identity: {idDisplay}");
        AnsiConsole.MarkupLine($"  Excluded from INSERT: [yellow]{string.Join(", ", detail.ColumnsToExclude)}[/]");
        AnsiConsole.MarkupLine($"  Insert columns ({detail.InsertColumns.Count}): [green]{string.Join(", ", detail.InsertColumns)}[/]");

        if (detail.PrimaryKeyColumns.Count > 0)
        {
            var pkList = string.Join(", ", detail.PrimaryKeyColumns);
            var confirmPk = AnsiConsole.Confirm(
                $"  Keep detected PK ({pkList}) excluded (destination auto-generates)?",
                true);

            if (!confirmPk)
            {
                AnsiConsole.MarkupLine("  [grey]PK will still be excluded — manual override not yet supported.[/]");
            }
        }
        else
        {
            AnsiConsole.MarkupLine("  [yellow]No primary key detected. May cause duplicate inserts.[/]");
            var cnt = AnsiConsole.Confirm("  Continue anyway?", true);
            if (!cnt) continue;
        }

        detailedTables.Add(detail);
    }

    if (detailedTables.Count == 0)
    {
        AnsiConsole.MarkupLine("[grey]No tables to migrate after review. Exiting.[/]");
        return 0;
    }

    // ── Step 7: Check destination & generate CREATE scripts ─────────────
    var sqlGenerator = new SqlGenerator();
    var createScripts = new Dictionary<string, string>();
    var tablesToRemove = new List<TableInfo>();

    foreach (var tbl in detailedTables)
    {
        var exists = await destSchema.TableExistsAsync(tbl.Schema, tbl.Name);
        if (!exists)
        {
            var createScript = sqlGenerator.GenerateCreateTableScript(tbl);
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[bold]Table [cyan]{EscapeMarkup(tbl.FullName)}[/] does not exist in destination.[/]");
            AnsiConsole.MarkupLine("[grey]Proposed CREATE TABLE script:[/]");
            AnsiConsole.Write(new Panel(createScript.TrimEnd())
            {
                Header = new PanelHeader($"CREATE TABLE {EscapeMarkup(tbl.FullName)}"),
                Border = BoxBorder.Rounded,
                Expand = false
            });

            var shouldCreate = AnsiConsole.Confirm($"Create {EscapeMarkup(tbl.FullName)} in destination?", true);
            if (shouldCreate)
            {
                createScripts[tbl.FullName] = createScript;
            }
            else
            {
                AnsiConsole.MarkupLine($"  [yellow]Skipping {EscapeMarkup(tbl.FullName)} — no target table.[/]");
                tablesToRemove.Add(tbl);
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"  [grey]✓ {EscapeMarkup(tbl.FullName)} exists in destination.[/]");
        }
    }

    foreach (var t in tablesToRemove)
        detailedTables.Remove(t);

    if (detailedTables.Count == 0)
    {
        AnsiConsole.MarkupLine("[grey]No tables to migrate after destination check. Exiting.[/]");
        return 0;
    }

    // ── Step 8: Display migration plan ──────────────────────────────────
    AnsiConsole.WriteLine();
    AnsiConsole.Write(new Rule("[bold]Migration Plan[/]").RuleStyle(Style.Parse("cyan")));

    var planTable = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn("Table")
        .AddColumn(new TableColumn("Source Rows").RightAligned())
        .AddColumn(new TableColumn("Insert Cols").RightAligned())
        .AddColumn("Excluded Cols")
        .AddColumn("Create in Dest?");

    foreach (var tbl in detailedTables)
    {
        planTable.AddRow(
            tbl.FullName,
            tbl.RowCount.ToString("N0"),
            tbl.InsertColumns.Count.ToString(),
            string.Join(", ", tbl.ColumnsToExclude),
            createScripts.ContainsKey(tbl.FullName) ? "[green]YES[/]" : "[grey]no[/]");
    }

    AnsiConsole.Write(planTable);
    AnsiConsole.WriteLine();

    var totalRows = detailedTables.Sum(t => t.RowCount);
    var totalBatches = (long)Math.Ceiling(totalRows / 1000.0);

    AnsiConsole.MarkupLine($"[bold]Total rows: {totalRows:N0}[/]");
    AnsiConsole.MarkupLine($"[grey]Batch size: 1000 | Estimated batches: {totalBatches:N0}[/]");
    AnsiConsole.MarkupLine($"Tables to create: [green]{createScripts.Count}[/] | Tables to insert: [yellow]{detailedTables.Count}[/]");

    // Show sample INSERT for first table
    var firstTable = detailedTables[0];
    AnsiConsole.WriteLine();
    AnsiConsole.MarkupLine("[grey]Sample INSERT syntax for first table:[/]");
    AnsiConsole.Write(new Panel(sqlGenerator.GenerateInsertPreview(firstTable))
    {
        Border = BoxBorder.Rounded,
        Expand = false
    });

    var execute = AnsiConsole.Confirm(
        "\n[bold]Execute this migration plan?[/]",
        true);

    if (!execute)
    {
        AnsiConsole.MarkupLine("[grey]Migration cancelled by user.[/]");
        return 0;
    }

    // ── Step 9: Execute migration ──────────────────────────────────────
    var migrationService = new MigrationService(destConnStr);
    var results = new List<MigrationResult>();
    var overallStart = DateTime.Now;

    // Create missing tables first
    foreach (var kvp in createScripts)
    {
        await migrationService.ExecuteCreateTableAsync(kvp.Value);
        AnsiConsole.MarkupLine($"  [green]✓ Created {kvp.Key}[/]");
    }

    if (createScripts.Count > 0)
        AnsiConsole.WriteLine();

    // Migrate data with progress bars
    await AnsiConsole.Progress()
        .AutoClear(false)
        .Columns(
            new TaskDescriptionColumn(),
            new ProgressBarColumn(),
            new PercentageColumn(),
            new RemainingTimeColumn())
        .StartAsync(async ctx =>
        {
            foreach (var tbl in detailedTables)
            {
                var result = new MigrationResult
                {
                    TableName = tbl.FullName,
                    TotalRows = tbl.RowCount
                };

                var task = ctx.AddTask($"[cyan]{EscapeMarkup(tbl.FullName)}[/]", maxValue: tbl.RowCount);
                var migrated = 0L;

                await foreach (var batch in sourceSchema.ReadDataBatchAsync(tbl, 1000))
                {
                    try
                    {
                        var rowsAffected = await migrationService.ExecuteInsertBatchAsync(tbl, batch);
                        migrated += rowsAffected;
                        task.Increment(rowsAffected);
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add(ex.Message);
                        result.RowsFailed += batch.Count;
                    }
                }

                task.StopTask();
                result.RowsMigrated = migrated;
                results.Add(result);
            }
        });

    var overallEnd = DateTime.Now;

    // ── Step 10: Completion report ─────────────────────────────────────
    AnsiConsole.WriteLine();
    AnsiConsole.Write(new Rule("[bold]Migration Report[/]").RuleStyle(Style.Parse("green")));

    var reportTable = new Table()
        .Border(TableBorder.Rounded)
        .AddColumn("Table")
        .AddColumn(new TableColumn("Migrated").RightAligned())
        .AddColumn(new TableColumn("Failed").RightAligned())
        .AddColumn("Status");

    foreach (var r in results)
    {
        reportTable.AddRow(
            r.TableName,
            r.RowsMigrated.ToString("N0"),
            r.RowsFailed > 0 ? $"[red]{r.RowsFailed:N0}[/]" : "0",
            r.Success ? "[green]OK[/]" : "[red]ERRORS[/]");
    }

    AnsiConsole.Write(reportTable);

    AnsiConsole.MarkupLine($"\n[bold]Elapsed: {(overallEnd - overallStart).TotalSeconds:N1}s[/]");
    AnsiConsole.MarkupLine($"[bold]Rows migrated: {results.Sum(r => r.RowsMigrated):N0}[/]");
    AnsiConsole.MarkupLine($"[bold]Rows failed: {results.Sum(r => r.RowsFailed):N0}[/]");

    var errors = results.Where(r => !r.Success).ToList();
    if (errors.Count > 0)
    {
        AnsiConsole.MarkupLine("\n[red bold]Errors:[/]");
        foreach (var e in errors)
        {
            foreach (var msg in e.Errors)
            {
                var truncated = msg.Length > 200 ? msg[..200] : msg;
                AnsiConsole.MarkupLine($"  [red]• {e.TableName}:[/] {truncated}");
            }
        }
    }

    AnsiConsole.MarkupLine("\n[bold green]Migration complete.[/] Press any key to exit.");
    Console.ReadKey(intercept: true);

    return 0;
}

// ── Non-interactive test mode (--test) ───────────────────────────────

static async Task<int> RunTestMigrationAsync(string sourceConnStr, string destConnStr)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine("=== EasyDataMigration — Test Mode ===");
    Console.WriteLine();

    var cs = new ConnectionService();
    var srcSch = new SchemaService(sourceConnStr);
    var destSch = new SchemaService(destConnStr);

    // ── Step 1: Test & show connections ───────────────────────────────
    var (srcOk, srcServer, srcDb, _) = await cs.TestConnectionAsync(sourceConnStr);
    var (dstOk, dstServer, dstDb, _) = await cs.TestConnectionAsync(destConnStr);

    Console.WriteLine($"Source : {(srcOk ? "OK" : "FAIL")} | {srcServer} | {srcDb}");
    Console.WriteLine($"Dest   : {(dstOk ? "OK" : "FAIL")} | {dstServer} | {dstDb}");

    if (!srcOk || !dstOk)
    {
        Console.WriteLine("Connection failed. Aborting.");
        return 1;
    }

    // ── Step 2: Discover tables ───────────────────────────────────────
    var tables = await srcSch.DiscoverTablesAsync();
    Console.WriteLine($"\nFound {tables.Count} table(s) in source.");

    // ── Step 3: Auto-select "Items" table ─────────────────────────────
    var itemsTable = tables.FirstOrDefault(t =>
        t.Name.Equals("Items", StringComparison.OrdinalIgnoreCase));

    if (itemsTable == null)
    {
        Console.WriteLine("\nTable 'Items' not found. Available tables:");
        foreach (var t in tables)
            Console.WriteLine($"  {t.FullName} ({t.RowCount:N0} rows)");
        return 1;
    }

    Console.WriteLine($"\nAuto-selected: {itemsTable.FullName} ({itemsTable.RowCount:N0} rows)");

    // ── Step 4: Discover FKs and auto-include referenced tables ────────
    var allFks = await srcSch.DiscoverForeignKeysAsync();
    var selectedList = new List<TableInfo> { itemsTable };
    var missingRefs = FindMissingReferencedTables(selectedList, allFks);

    if (missingRefs.Count > 0)
    {
        Console.WriteLine($"\nItems has FKs to {missingRefs.Count} reference table(s) — auto-including:");
        foreach (var mr in missingRefs)
        {
            var refTable = tables.FirstOrDefault(t =>
                t.FullName.Equals(mr, StringComparison.OrdinalIgnoreCase));
            if (refTable != null)
            {
                Console.WriteLine($"  + {refTable.FullName} ({refTable.RowCount:N0} rows)");
                selectedList.Add(refTable);
            }
        }
    }

    selectedList = SortByDependencies(selectedList, allFks);

    Console.WriteLine($"\nMigration order (FK-safe):");
    for (int i = 0; i < selectedList.Count; i++)
        Console.WriteLine($"  {i + 1}. {selectedList[i].FullName}");

    // ── Step 5: Discover details & migrate each table ──────────────────
    var gen = new SqlGenerator();
    var mig = new MigrationService(destConnStr);
    var overallOk = true;

    foreach (var tbl in selectedList)
    {
        var detail = await srcSch.DiscoverTableDetailsAsync(tbl.Schema, tbl.Name);

        Console.WriteLine($"\n--- {detail.FullName} ---");
        Console.WriteLine($"  Columns: {detail.Columns.Count} | PK: {string.Join(", ", detail.PrimaryKeyColumns)}");
        Console.WriteLine($"  Excluded: {string.Join(", ", detail.ColumnsToExclude)}");
        Console.WriteLine($"  Insert:   {string.Join(", ", detail.InsertColumns)}");

        var destExists = await destSch.TableExistsAsync(detail.Schema, detail.Name);
        Console.WriteLine($"  Exists in destination: {destExists}");

        if (!destExists)
        {
            var createScript = gen.GenerateCreateTableScript(detail);
            try
            {
                await mig.ExecuteCreateTableAsync(createScript);
                Console.WriteLine("  Created table.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  CREATE FAILED: {ex.Message}");
                overallOk = false;
                continue;
            }
        }

        Console.WriteLine(gen.GenerateInsertPreview(detail));
        Console.WriteLine($"  Migrating {detail.RowCount:N0} rows...");

        var migrated = 0L;
        var failed = 0L;
        var started = DateTime.Now;

        await foreach (var batch in srcSch.ReadDataBatchAsync(detail, 1000))
        {
            try
            {
                var rows = await mig.ExecuteInsertBatchAsync(detail, batch);
                migrated += rows;
                Console.Write($"\r    {migrated:N0} / {detail.RowCount:N0}");
            }
            catch (Exception ex)
            {
                failed += batch.Count;
                Console.WriteLine($"\n    BATCH ERROR: {ex.Message}");
            }
        }

        var elapsed = DateTime.Now - started;
        Console.WriteLine($"\n  Done in {elapsed.TotalSeconds:N1}s | Migrated: {migrated:N0} | Failed: {failed:N0}");

        if (failed > 0) overallOk = false;
    }

    Console.WriteLine($"\n=== Migration {(overallOk ? "SUCCESS" : "completed with ERRORS")} ===");
    return overallOk ? 0 : 1;
}
