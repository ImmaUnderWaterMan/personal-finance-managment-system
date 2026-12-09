using Npgsql;

namespace PersonalFinance.Persistence.Migrations;

public sealed record SchemaMigrationResult(int CurrentVersion, int AppliedCount, bool AdoptedLegacySchema, bool CreatedDatabase);

public sealed class SchemaMigrationException(string message) : InvalidOperationException(message);

public sealed class DatabaseSchemaMigrator
{
    private const long LockKey = 0x50465F534348454D;
    private static readonly string[] Tables = ["accounts", "users", "categories", "transactions", "budgets"];
    private readonly SqlMigration[] migrations;

    public DatabaseSchemaMigrator(IReadOnlyList<SqlMigration>? migrations = null)
    {
        this.migrations = (migrations ?? DatabaseMigrations.Load()).ToArray();
        if (this.migrations.Length < 5 || this.migrations.Where((m, i) => m.Version != i + 1 || string.IsNullOrWhiteSpace(m.Sql)).Any())
            throw new ArgumentException("Миграции должны иметь последовательные версии от 1 и включать пять исходных скриптов.", nameof(migrations));
    }

    public async Task<SchemaMigrationResult> UpdateAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(options.Database)) throw new SchemaMigrationException("Укажите имя обновляемой базы данных.");
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        var created = false;
        try { await connection.OpenAsync(cancellationToken); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            await CreateDatabaseAsync(options, cancellationToken);
            await connection.OpenAsync(cancellationToken);
            created = true;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync("SET LOCAL lock_timeout = '30s';", connection, transaction, cancellationToken);
        await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
        {
            acquire.Parameters.AddWithValue("key", LockKey);
            await acquire.ExecuteNonQueryAsync(cancellationToken);
        }

        var adopted = false;
        if (!await ExistsAsync("public.schema_migrations", connection, transaction, cancellationToken))
        {
            var existing = 0;
            foreach (var table in Tables)
                if (await ExistsAsync("public." + table, connection, transaction, cancellationToken)) existing++;
            if (existing is > 0 and < 5)
                throw new SchemaMigrationException("Найдена неполная исходная схема. Восстановите её из резервной копии или проверьте вручную.");
            if (existing == 5)
            {
                await ValidateLegacyAsync(connection, transaction, cancellationToken);
                adopted = true;
            }
            await ExecuteAsync("""
                CREATE TABLE public.schema_migrations (
                    version integer PRIMARY KEY CHECK (version > 0),
                    name text NOT NULL,
                    checksum varchar(64) NOT NULL,
                    applied_at timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    is_baseline boolean NOT NULL DEFAULT false
                );
                """, connection, transaction, cancellationToken);
            if (adopted)
                foreach (var migration in migrations.Take(5))
                    await RecordAsync(migration, true, connection, transaction, cancellationToken);
        }

        var applied = new List<(int Version, string Name, string Checksum)>();
        await using (var read = new NpgsqlCommand("SELECT version, name, checksum FROM public.schema_migrations ORDER BY version", connection, transaction))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) applied.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        for (var i = 0; i < applied.Count; i++)
        {
            if (i >= migrations.Length || applied[i].Version != i + 1)
                throw new SchemaMigrationException("История миграций имеет пропуски либо версия базы новее приложения. Используйте подходящую версию приложения.");
            if (applied[i].Name != migrations[i].Name || applied[i].Checksum != migrations[i].Checksum)
                throw new SchemaMigrationException($"Не совпадает имя или контрольная сумма миграции {applied[i].Version}. Не изменяйте уже применённые скрипты.");
        }

        foreach (var migration in migrations.Skip(applied.Count))
        {
            await ExecuteAsync(migration.CommandText, connection, transaction, cancellationToken);
            await RecordAsync(migration, false, connection, transaction, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(migrations[^1].Version, migrations.Length - applied.Count, adopted, created);
    }

    private static async Task CreateDatabaseAsync(NpgsqlConnectionStringBuilder target, CancellationToken token)
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "postgres", Pooling = false };
        await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
        await admin.OpenAsync(token);
        using var builder = new NpgsqlCommandBuilder();
        await using var command = new NpgsqlCommand("CREATE DATABASE " + builder.QuoteIdentifier(target.Database!), admin);
        try { await command.ExecuteNonQueryAsync(token); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.DuplicateDatabase) { }
    }

    private async Task ValidateLegacyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        // Compare the existing objects with the same five SQL files in an isolated schema.
        // No user rows are copied or changed; the reference schema lives only in this transaction.
        var reference = "pf_schema_check_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync("SET LOCAL search_path = pg_catalog; CREATE SCHEMA " + reference + ";", connection, transaction, token);
        foreach (var migration in migrations.Take(5))
            await ExecuteAsync(migration.CommandText.Replace("public.", reference + ".", StringComparison.Ordinal), connection, transaction, token);
        var expected = await ReadDefinitionAsync(reference, connection, transaction, token);
        var actual = await ReadDefinitionAsync("public", connection, transaction, token);
        if (!actual.SequenceEqual(expected.Select(value => value.Replace(reference + ".", "public.", StringComparison.Ordinal)).OrderBy(value => value, StringComparer.Ordinal)))
            throw new SchemaMigrationException("Существующая схема отличается от исходных SQL-скриптов: проверьте столбцы, ограничения и индексы. Автоматическое принятие отменено.");
        // All objects in this schema were created above by this migration, never by the user.
        await ExecuteAsync("DROP SCHEMA " + reference + " CASCADE;", connection, transaction, token);
    }

    private static async Task<string[]> ReadDefinitionAsync(string schema, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        const string sql = """
            WITH managed AS (
                SELECT c.* FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @schema AND c.relname = ANY(@tables)
            )
            SELECT concat_ws('|', 'table', c.relname, c.relkind::text, c.relrowsecurity::text, c.relforcerowsecurity::text) FROM managed c
            UNION ALL
            SELECT concat_ws('|', 'column', c.relname, a.attnum::text, a.attname,
                pg_catalog.format_type(a.atttypid, a.atttypmod), a.attnotnull::text,
                coalesce(pg_catalog.pg_get_expr(d.adbin, d.adrelid), ''), a.attidentity::text, a.attgenerated::text)
            FROM managed c JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            UNION ALL
            SELECT concat_ws('|', 'constraint', c.relname, k.conname, k.convalidated::text, pg_catalog.pg_get_constraintdef(k.oid, true))
            FROM managed c JOIN pg_catalog.pg_constraint k ON k.conrelid = c.oid
            UNION ALL
            SELECT concat_ws('|', 'index', c.relname, i.indisvalid::text, pg_catalog.pg_get_indexdef(i.indexrelid))
            FROM managed c JOIN pg_catalog.pg_index i ON i.indrelid = c.oid
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("tables", Tables);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(reader.GetString(0));
        return rows.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    private static async Task<bool> ExistsAsync(string name, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", connection, transaction);
        command.Parameters.AddWithValue("name", name);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task RecordAsync(SqlMigration migration, bool baseline, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("INSERT INTO public.schema_migrations(version,name,checksum,is_baseline) VALUES (@version,@name,@checksum,@baseline)", connection, transaction);
        command.Parameters.AddWithValue("version", migration.Version);
        command.Parameters.AddWithValue("name", migration.Name);
        command.Parameters.AddWithValue("checksum", migration.Checksum);
        command.Parameters.AddWithValue("baseline", baseline);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task ExecuteAsync(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(token);
    }
}
