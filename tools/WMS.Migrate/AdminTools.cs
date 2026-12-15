using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace WMS.Migrate;

/// <summary>
/// Local recovery commands for people who are locked out of their own install:
///   list-admins                         — show tenants, their ADMIN users and SuperAdmins
///   reset-password &lt;email&gt; [--tenant=CODE] — set a new password for a tenant user
///   reset-password &lt;email&gt; --superadmin   — set a new password for a SuperAdmin
/// The password is typed at a hidden prompt (twice), checked against the app's
/// password policy and hashed with BCrypt cost 12 — the same as the web app.
/// The command also unlocks the account and clears MustChangePassword.
/// Nothing is printed or logged except the email and the tenant it touched.
/// </summary>
internal static class AdminTools
{
    public static bool Handles(string command) => command is "reset-password" or "list-admins" or "seed-oms-sample" or "seed-pack-sample";

    public static async Task<int> RunAsync(string[] args)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args.Where(a => a.StartsWith("--ConnectionStrings", StringComparison.OrdinalIgnoreCase)).ToArray())
            .Build();

        var master = config.GetConnectionString("MasterDb")
            ?? throw new InvalidOperationException("ConnectionString 'MasterDb' not configured");
        var template = config.GetConnectionString("TenantTemplate")
            ?? throw new InvalidOperationException("ConnectionString 'TenantTemplate' not configured");

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "list-admins" => await ListAdminsAsync(master, template),
                "seed-oms-sample" => await SeedOmsSampleAsync(args, master, template),
                "seed-pack-sample" => await SeedPackSampleAsync(args, master, template),
                _ => await ResetAsync(args, master, template),
            };
        }
        catch (SqlException ex)
        {
            Console.Error.WriteLine($"Database error: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> ListAdminsAsync(string master, string template)
    {
        await using var m = new SqlConnection(master);
        await m.OpenAsync();

        Console.WriteLine("SuperAdmins (log in at /SuperAdmin/Auth/Login):");
        await using (var cmd = new SqlCommand(
            "SELECT Email, IsActive, LockedUntil FROM master.SuperAdmins ORDER BY Email", m))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            var any = false;
            while (await r.ReadAsync())
            {
                any = true;
                Console.WriteLine($"  {r.GetString(0)}{(r.GetBoolean(1) ? "" : "  (inactive)")}{(r.IsDBNull(2) ? "" : "  (locked)")}");
            }
            if (!any) Console.WriteLine("  (none)");
        }

        foreach (var (code, dbName) in await ReadTenantsAsync(m))
        {
            Console.WriteLine();
            Console.WriteLine($"Tenant {code}  (database {dbName}) — ADMIN users:");
            try
            {
                await using var t = new SqlConnection(BuildTenantConnection(template, dbName));
                await t.OpenAsync();
                await using var cmd = new SqlCommand(@"
                    SELECT DISTINCT u.Email, u.IsActive, u.LockedUntil
                    FROM security.Users u
                    JOIN security.UserRoles ur ON ur.UserId = u.Id
                    JOIN security.Roles r ON r.Id = ur.RoleId
                    WHERE r.Code = 'ADMIN'
                    ORDER BY u.Email", t);
                await using var r = await cmd.ExecuteReaderAsync();
                var any = false;
                while (await r.ReadAsync())
                {
                    any = true;
                    Console.WriteLine($"  {r.GetString(0)}{(r.GetBoolean(1) ? "" : "  (inactive)")}{(r.IsDBNull(2) ? "" : "  (locked)")}");
                }
                if (!any) Console.WriteLine("  (none)");
            }
            catch (SqlException ex)
            {
                Console.WriteLine($"  (cannot read: {ex.Message})");
            }
        }
        return 0;
    }

    static async Task<int> ResetAsync(string[] args, string master, string template)
    {
        var positional = args.Skip(1).Where(a => !a.StartsWith("--")).ToList();
        if (positional.Count == 0)
        {
            Console.Error.WriteLine("Usage: reset-password <email> [--tenant=CODE] | reset-password <email> --superadmin");
            return 1;
        }
        var email = positional[0].Trim();
        var superAdmin = args.Any(a => a.Equals("--superadmin", StringComparison.OrdinalIgnoreCase));
        var tenantCode = args.FirstOrDefault(a => a.StartsWith("--tenant=", StringComparison.OrdinalIgnoreCase))?["--tenant=".Length..].Trim();

        await using var m = new SqlConnection(master);
        await m.OpenAsync();

        // Work out the target database(s) before asking for a password.
        var targets = new List<(string Label, string ConnString)>();
        if (superAdmin)
        {
            if (!await ExistsAsync(m, "SELECT COUNT(*) FROM master.SuperAdmins WHERE Email = @e", email))
            {
                Console.Error.WriteLine($"No SuperAdmin with email {email}. Run 'list-admins' to see who exists.");
                return 1;
            }
            targets.Add(("SuperAdmin", master));
        }
        else
        {
            var tenants = await ReadTenantsAsync(m);
            if (!string.IsNullOrEmpty(tenantCode))
            {
                tenants = tenants.Where(t => t.Code.Equals(tenantCode, StringComparison.OrdinalIgnoreCase)).ToList();
                if (tenants.Count == 0)
                {
                    Console.Error.WriteLine($"No active tenant with code {tenantCode}.");
                    return 1;
                }
            }
            foreach (var (code, dbName) in tenants)
            {
                var cs = BuildTenantConnection(template, dbName);
                try
                {
                    await using var t = new SqlConnection(cs);
                    await t.OpenAsync();
                    if (await ExistsAsync(t, "SELECT COUNT(*) FROM security.Users WHERE Email = @e", email))
                        targets.Add(($"tenant {code}", cs));
                }
                catch (SqlException ex)
                {
                    Console.WriteLine($"(skipped tenant {code}: {ex.Message})");
                }
            }
            if (targets.Count == 0)
            {
                Console.Error.WriteLine($"No user {email} found in any active tenant. Run 'list-admins' to see who exists.");
                return 1;
            }
        }

        Console.WriteLine($"Setting a new password for {email} in: {string.Join(", ", targets.Select(t => t.Label))}");
        Console.WriteLine("Rules: at least 8 characters, with an upper-case letter, a lower-case letter and a digit.");
        var pw = ReadSecret("New password: ");
        var problem = PolicyProblem(pw);
        if (problem is not null) { Console.Error.WriteLine(problem); return 1; }
        if (ReadSecret("Type it again: ") != pw) { Console.Error.WriteLine("The two passwords do not match. Nothing changed."); return 1; }

        var hash = BCrypt.Net.BCrypt.HashPassword(pw, 12);
        foreach (var (label, cs) in targets)
        {
            await using var c = new SqlConnection(cs);
            await c.OpenAsync();
            var table = superAdmin ? "master.SuperAdmins" : "security.Users";
            await using var cmd = new SqlCommand($@"
                UPDATE {table}
                SET PasswordHash = @h, FailedLoginAttempts = 0, LockedUntil = NULL,
                    MustChangePassword = 0, IsActive = 1, UpdatedAt = SYSUTCDATETIME()
                WHERE Email = @e", c);
            cmd.Parameters.AddWithValue("@h", hash);
            cmd.Parameters.AddWithValue("@e", email);
            var n = await cmd.ExecuteNonQueryAsync();
            Console.WriteLine($"  {label}: {(n > 0 ? "password set, account unlocked" : "no row updated")}");
        }
        return 0;
    }

    // Sample Owner + 12 SKUs + stock + a Shopee shop with SKU mappings, so the OMS
    // screens have something to show. Script: Seeds/Demo/oms_sample.sql (idempotent).
    static async Task<int> SeedOmsSampleAsync(string[] args, string master, string template)
    {
        string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 3)..].Trim();
        var tenantCode = Opt("tenant");
        var whCode = Opt("warehouse");

        await using var m = new SqlConnection(master);
        await m.OpenAsync();
        var tenants = await ReadTenantsAsync(m);
        if (!string.IsNullOrEmpty(tenantCode))
            tenants = tenants.Where(t => t.Code.Equals(tenantCode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (tenants.Count != 1)
        {
            Console.Error.WriteLine(tenants.Count == 0
                ? $"No active tenant {tenantCode}."
                : "More than one tenant. Add --tenant=CODE, one of: " + string.Join(", ", tenants.Select(t => t.Code)));
            return 1;
        }
        var (code, dbName) = tenants[0];

        var bulk = args.Any(a => a.Equals("--bulk", StringComparison.OrdinalIgnoreCase));
        var conn = BuildTenantConnection(template, dbName);

        var (result, wh) = await RunSeedScriptAsync("oms_sample.sql", conn, whCode);
        switch (result)
        {
            case "created":
                Console.WriteLine($"Tenant {code}: sample data created in warehouse {wh}.");
                Console.WriteLine("  Owner SAMPLE, 12 SKUs SMP-001..SMP-012 with stock (SMP-010 low, SMP-012 none),");
                Console.WriteLine("  shop SMP-SHOPEE with 7 listings: 5 single mappings, 1 bundle, 1 unmapped.");
                break;
            case "exists":
                Console.WriteLine($"Tenant {code}: sample data already there (warehouse {wh}). Nothing changed.");
                break;
            case "no-warehouse":
                Console.Error.WriteLine($"Tenant {code}: no active warehouse {(whCode ?? "")}. Nothing changed.");
                return 1;
            default:
                Console.Error.WriteLine("Unexpected result from the seed script.");
                return 1;
        }
        if (!bulk) return 0;

        // --bulk: about 50 rows for every OMS screen (orders, parcels, COD, returns,
        // tax docs, billing, ...). Script: Seeds/Demo/oms_sample_bulk.sql (idempotent).
        (result, _) = await RunSeedScriptAsync("oms_sample_bulk.sql", conn, whCode);
        switch (result)
        {
            case "created":
                Console.WriteLine($"Tenant {code}: bulk sample created for owner SAMPLE (about 50 rows per OMS screen,");
                Console.WriteLine("  orders SB-2001..SB-2075, shops SMP-LAZADA/TIKTOK/WEB/LINE).");
                return 0;
            case "exists":
                Console.WriteLine($"Tenant {code}: bulk sample already there. Nothing changed.");
                return 0;
            case "no-sample":
                Console.Error.WriteLine($"Tenant {code}: owner SAMPLE missing. Nothing changed.");
                return 1;
            default:
                Console.Error.WriteLine("Unexpected result from the bulk seed script.");
                return 1;
        }
    }

    /// <summary>
    /// seed-pack-sample: picked SOs ready for the pack station (B2C/OMS-linked, serial, B2B multi-carton),
    /// pack stations PK-01..03 and boxes. Script: Seeds/Demo/pack_sample.sql (idempotent).
    /// </summary>
    static async Task<int> SeedPackSampleAsync(string[] args, string master, string template)
    {
        string? Opt(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.OrdinalIgnoreCase))?[(name.Length + 3)..].Trim();
        var tenantCode = Opt("tenant");
        var whCode = Opt("warehouse");

        await using var m = new SqlConnection(master);
        await m.OpenAsync();
        var tenants = await ReadTenantsAsync(m);
        if (!string.IsNullOrEmpty(tenantCode))
            tenants = tenants.Where(t => t.Code.Equals(tenantCode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (tenants.Count != 1)
        {
            Console.Error.WriteLine(tenants.Count == 0
                ? $"No active tenant {tenantCode}."
                : "More than one tenant. Add --tenant=CODE, one of: " + string.Join(", ", tenants.Select(t => t.Code)));
            return 1;
        }
        var (code, dbName) = tenants[0];
        var (result, wh) = await RunSeedScriptAsync("pack_sample.sql", BuildTenantConnection(template, dbName), whCode);
        switch (result)
        {
            case "created":
                Console.WriteLine($"Tenant {code}: pack sample created in warehouse {wh}.");
                Console.WriteLine("  Stations PK-01..PK-03, boxes BOX-S/M/L, ENV-A4, SMP-BRAND (owner SAMPLE, hotkeys 1-5).");
                Console.WriteLine("  Picked orders to scan on /PackStation: SO-PKS-0001..0004 (B2C, from OMS when available),");
                Console.WriteLine("  SO-PKS-0005 (SMP-005 is serial: scan it, then any serial e.g. SN-0001), SO-PKS-0006 (B2B, multi-carton).");
                return 0;
            case "exists":
                Console.WriteLine($"Tenant {code}: pack sample already there (warehouse {wh}). Nothing changed.");
                return 0;
            case "no-sample":
                Console.Error.WriteLine($"Tenant {code}: owner SAMPLE missing. Run seed-oms-sample first. Nothing changed.");
                return 1;
            case "no-warehouse":
                Console.Error.WriteLine($"Tenant {code}: no active warehouse {(whCode ?? "")}. Nothing changed.");
                return 1;
            case "no-customer":
                Console.Error.WriteLine($"Tenant {code}: no active customer to put on the orders. Nothing changed.");
                return 1;
            default:
                Console.Error.WriteLine("Unexpected result from the seed script.");
                return 1;
        }
    }

    static async Task<(string? Result, string? Warehouse)> RunSeedScriptAsync(string file, string conn, string? whCode)
    {
        string sql;
        await using (var res = typeof(AdminTools).Assembly.GetManifestResourceStream("WMS.Migrate.Seeds.Demo." + file)
                         ?? throw new InvalidOperationException($"embedded {file} missing"))
        using (var reader = new StreamReader(res))
            sql = await reader.ReadToEndAsync();

        await using var t = new SqlConnection(conn);
        await t.OpenAsync();
        await using var cmd = new SqlCommand(sql, t) { CommandTimeout = 300 };
        cmd.Parameters.AddWithValue("@whCode", (object?)whCode ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync();
        string? result = null, wh = null;
        do
        {
            while (await r.ReadAsync())
            {
                if (r.FieldCount >= 2 && r.GetName(0) == "Result")
                {
                    result = r.GetString(0);
                    wh = r.IsDBNull(1) ? null : r.GetString(1);
                }
            }
        } while (await r.NextResultAsync());
        return (result, wh);
    }

    // Mirrors WMS.BLL PasswordPolicy (kept here so the migrator stays free of BLL references).
    static string? PolicyProblem(string pw)
    {
        if (pw.Length < 8) return "Password must be at least 8 characters. Nothing changed.";
        if (!pw.Any(char.IsUpper)) return "Password must contain an upper-case letter. Nothing changed.";
        if (!pw.Any(char.IsLower)) return "Password must contain a lower-case letter. Nothing changed.";
        if (!pw.Any(char.IsDigit)) return "Password must contain a digit. Nothing changed.";
        return null;
    }

    static string ReadSecret(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected)
        {
            var line = Console.ReadLine() ?? "";
            Console.WriteLine();
            return line;
        }
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); }
                continue;
            }
            if (!char.IsControl(key.KeyChar)) { sb.Append(key.KeyChar); Console.Write('*'); }
        }
        Console.WriteLine();
        return sb.ToString();
    }

    static async Task<bool> ExistsAsync(SqlConnection c, string sql, string email)
    {
        await using var cmd = new SqlCommand(sql, c);
        cmd.Parameters.AddWithValue("@e", email);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
    }

    static async Task<List<(string Code, string DbName)>> ReadTenantsAsync(SqlConnection m)
    {
        var list = new List<(string, string)>();
        await using var cmd = new SqlCommand(
            "SELECT Code, DatabaseName FROM master.Tenants WHERE Status = 'Active' ORDER BY Code", m);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    static string BuildTenantConnection(string template, string databaseName)
    {
        if (template.Contains("{0}", StringComparison.Ordinal))
            return string.Format(template, databaseName);
        if (template.Contains("WMS_TenantTemplate", StringComparison.OrdinalIgnoreCase))
            return template.Replace("WMS_TenantTemplate", databaseName, StringComparison.OrdinalIgnoreCase);
        return new SqlConnectionStringBuilder(template) { InitialCatalog = databaseName }.ConnectionString;
    }
}
