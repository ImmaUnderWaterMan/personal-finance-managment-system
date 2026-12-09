using System.Security.Cryptography;
using System.Text;

namespace PersonalFinance.Persistence.Migrations;

public sealed record SqlMigration(int Version, string Name, string Sql)
{
    public string Checksum => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Sql.Replace("\r\n", "\n").TrimStart('\uFEFF'))));

    public string CommandText
    {
        get
        {
            var sql = Sql.Trim().TrimStart('\uFEFF');
            if (sql.StartsWith("BEGIN;", StringComparison.OrdinalIgnoreCase) && sql.EndsWith("COMMIT;", StringComparison.OrdinalIgnoreCase))
                return sql[6..^7];
            return sql;
        }
    }
}

public static class DatabaseMigrations
{
    public static IReadOnlyList<SqlMigration> Load()
    {
        const string prefix = "PersonalFinance.Database.";
        var assembly = typeof(DatabaseMigrations).Assembly;
        return assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal).Select(resource =>
            {
                var name = resource[prefix.Length..];
                using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
                return new SqlMigration(int.Parse(name[..3], System.Globalization.CultureInfo.InvariantCulture), name, reader.ReadToEnd());
            }).ToArray();
    }
}
