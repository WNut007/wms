using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace WMS.Migrate;

/// <summary>
/// ADR-022 §8 sandbox: <c>create-sandbox --tenant=CODE [--reset]</c>
///   1. creates {DatabaseName}_Sandbox next to the tenant DB (--reset drops it first),
///   2. runs the tenant migrations on it,
///   3. on a new DB copies the master + security data (same Ids) so sandbox calls see the
///      customer's real Storers, SKUs, Pack Keys and warehouses, but none of their stock or documents.
/// sandbox-api.shipcodehub.com (Api:Environment=test) reads and writes business data there;
/// API clients, keys and the call log stay in the live tenant DB.
/// </summary>
internal static class SandboxTools
{
    public const string Suffix = "_Sandbox";
    private static readonly string[] CopySchemas = { "master", "security" };

    public static async Task<bool> DatabaseExistsAsync(string anyConn, string db)
    {
        await using var c = new SqlConnection(anyConn);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @n", c);
        cmd.Parameters.AddWithValue("@n", db);
        return (int)(await cmd.ExecuteScalarAsync())! > 0;
    }

    public static async Task<int> RunAsync(string[] args, Func<string, int> migrate, Func<string, string, string> buildConn)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args.Where(a => a.StartsWith("--ConnectionStrings", StringComparison.OrdinalIgnoreCase)).ToArray())
            .Build();
        var master = config.GetConnectionString("MasterDb") ?? throw new InvalidOperationException("MasterDb not configured");
        var template = config.GetConnectionString("TenantTemplate") ?? throw new InvalidOperationException("TenantTemplate not configured");
        var code = args.FirstOrDefault(a => a.StartsWith("--tenant=", StringComparison.OrdinalIgnoreCase))?["--tenant=".Length..];
        var reset = args.Any(a => a.Equals("--reset", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(code))
        {
            Console.Error.WriteLine("Usage: create-sandbox --tenant=CODE [--reset]");
            return 1;
        }

        string? source;
        await using (var m = new SqlConnection(master))
        {
            await m.OpenAsync();
            await using var cmd = new SqlCommand("SELECT DatabaseName FROM master.Tenants WHERE Code = @c", m);
            cmd.Parameters.AddWithValue("@c", code);
            source = (string?)await cmd.ExecuteScalarAsync();
        }
        if (source is null)
        {
            Console.Error.WriteLine($"Tenant '{code}' not found.");
            return 1;
        }
        var target = source + Suffix;
        var srcConn = buildConn(template, source);
        var exists = await DatabaseExistsAsync(srcConn, target);

        await using (var c = new SqlConnection(srcConn))
        {
            await c.OpenAsync();
            if (exists && reset)
            {
                Console.WriteLine($"Dropping {target} ...");
                await Exec(c, $"ALTER DATABASE [{target}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{target}];");
                exists = false;
            }
            if (!exists)
            {
                Console.WriteLine($"Creating {target} ...");
                await Exec(c, $"CREATE DATABASE [{target}];");
            }
        }

        var tgtConn = buildConn(template, target);
        Console.WriteLine($"Migrating {target} ...");
        var rc = migrate(tgtConn);
        if (rc != 0) return rc;

        if (exists)
        {
            Console.WriteLine($"{target} already existed: schema migrated, data left as is (use --reset to start over).");
            return 0;
        }

        Console.WriteLine($"Copying {string.Join(" + ", CopySchemas)} data from {source} ...");
        await using (var t = new SqlConnection(tgtConn))
        {
            await t.OpenAsync();
            var tables = await TablesAsync(t);
            // Constraints + triggers off while the copy runs; FKs re-checked at the end.
            foreach (var tb in tables) await Exec(t, $"ALTER TABLE {tb} NOCHECK CONSTRAINT ALL; DISABLE TRIGGER ALL ON {tb};");
            var copied = 0;
            foreach (var tb in tables.Where(x => CopySchemas.Any(s => x.StartsWith("[" + s + "]"))))
            {
                var cols = await ColumnsAsync(t, tb);
                if (cols.Count == 0) continue;
                var list = string.Join(", ", cols.Select(x => "[" + x.Name + "]"));
                var identity = cols.Any(x => x.Identity);
                var sql = $"DELETE FROM {tb};" +
                          (identity ? $" SET IDENTITY_INSERT {tb} ON;" : "") +
                          $" INSERT INTO {tb} ({list}) SELECT {list} FROM [{source}].{tb};" +
                          (identity ? $" SET IDENTITY_INSERT {tb} OFF;" : "");
                await Exec(t, sql);
                copied++;
            }
            foreach (var tb in tables) await Exec(t, $"ENABLE TRIGGER ALL ON {tb}; ALTER TABLE {tb} WITH CHECK CHECK CONSTRAINT ALL;");
            Console.WriteLine($"Copied {copied} tables. Sandbox ready: {target}");
        }
        return 0;
    }

    private static async Task<List<string>> TablesAsync(SqlConnection c)
    {
        var list = new List<string>();
        await using var cmd = new SqlCommand(@"
            SELECT QUOTENAME(s.name) + '.' + QUOTENAME(t.name) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0 AND t.name <> 'VersionInfo' ORDER BY s.name, t.name;", c);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    private sealed record Col(string Name, bool Identity);

    private static async Task<List<Col>> ColumnsAsync(SqlConnection c, string table)
    {
        var list = new List<Col>();
        await using var cmd = new SqlCommand(@"
            SELECT name, is_identity FROM sys.columns
            WHERE object_id = OBJECT_ID(@t) AND is_computed = 0 AND system_type_id <> 189 ORDER BY column_id;", c);
        cmd.Parameters.AddWithValue("@t", table);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new Col(r.GetString(0), r.GetBoolean(1)));
        return list;
    }

    private static async Task Exec(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 600 };
        await cmd.ExecuteNonQueryAsync();
    }
}
