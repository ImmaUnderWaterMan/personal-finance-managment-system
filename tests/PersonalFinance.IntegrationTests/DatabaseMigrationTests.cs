using Npgsql;
using PersonalFinance.Persistence.Migrations;
using Xunit;

namespace PersonalFinance.IntegrationTests;

public sealed class DatabaseMigrationTests
{
    [Fact]
    public void Migration_checksum_and_transaction_body_are_independent_of_windows_line_endings()
    {
        var windows = new SqlMigration(1, "001_test.sql", "\uFEFFBEGIN;\r\nSELECT 1;\r\nCOMMIT;");
        var linux = new SqlMigration(1, "001_test.sql", "BEGIN;\nSELECT 1;\nCOMMIT;");
        Assert.Equal(windows.Checksum, linux.Checksum);
        Assert.Equal("SELECT 1;", windows.CommandText.Trim());
        Assert.NotEqual(linux.Checksum, (linux with { Sql = "SELECT 2;" }).Checksum);
    }

    [Fact]
    public void Published_assembly_contains_the_initial_schema_and_ordered_upgrade_scripts()
    {
        var migrations = DatabaseMigrations.Load();
        Assert.Equal(Enumerable.Range(1, 6), migrations.Select(m => m.Version));
        Assert.Equal("001_create_accounts.sql", migrations[0].Name);
        Assert.Equal("006_transaction_history_order.sql", migrations[^1].Name);
        Assert.All(migrations, migration => Assert.False(string.IsNullOrWhiteSpace(migration.CommandText)));
    }

    [PostgresFact]
    public async Task Missing_database_is_created_initialized_and_repeat_is_a_noop()
    {
        await using var database = new MigrationDatabase();
        var first = await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        Assert.True(first.CreatedDatabase);
        Assert.False(first.AdoptedLegacySchema);
        Assert.Equal(6, first.AppliedCount);
        Assert.Equal(6, first.CurrentVersion);
        Assert.Equal(6L, await database.Scalar("SELECT count(*) FROM public.schema_migrations"));
        Assert.Equal(5L, await database.Scalar("SELECT count(*) FROM information_schema.tables WHERE table_schema='public' AND table_name IN ('users','accounts','categories','transactions','budgets')"));
        Assert.True((bool)(await database.Scalar("SELECT to_regclass('public.ix_transactions_user_date_id') IS NOT NULL"))!);
        var repeat = await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        Assert.Equal(0, repeat.AppliedCount);
        Assert.False(repeat.CreatedDatabase);
        Assert.False(repeat.AdoptedLegacySchema);
    }

    [PostgresFact]
    public async Task Legacy_database_is_verified_adopted_and_preserves_every_user_value()
    {
        await using var database = new MigrationDatabase();
        await database.CreateEmpty();
        foreach (var migration in DatabaseMigrations.Load().Take(5)) await database.Execute(migration.Sql);
        await database.Seed();
        var before = await database.Snapshot();
        var result = await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        Assert.True(result.AdoptedLegacySchema);
        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(before, await database.Snapshot());
        Assert.Equal(5L, await database.Scalar("SELECT count(*) FROM public.schema_migrations WHERE is_baseline"));
        Assert.Equal(6L, await database.Scalar("SELECT count(*) FROM public.schema_migrations"));
        Assert.Equal(0L, await database.Scalar("SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'pf_schema_check_%'"));
        Assert.Equal(0, (await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString)).AppliedCount);
    }

    [PostgresFact]
    public async Task Legacy_constraints_after_dump_style_reparse_are_accepted_without_data_changes()
    {
        await using var database = new MigrationDatabase();
        await database.CreateEmpty();
        foreach (var migration in DatabaseMigrations.Load().Take(5)) await database.Execute(migration.Sql);
        var definition = (string)(await database.Scalar("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='public.budgets'::regclass AND conname='ck_budgets_period'"))!;
        await database.Execute("ALTER TABLE public.budgets DROP CONSTRAINT ck_budgets_period; ALTER TABLE public.budgets ADD CONSTRAINT ck_budgets_period " + definition);
        await database.Seed();
        var before = await database.Snapshot();
        var result = await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        Assert.True(result.AdoptedLegacySchema);
        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(before, await database.Snapshot());
    }

    [PostgresFact]
    public async Task Version_five_is_upgraded_to_six_without_rewriting_data_or_history()
    {
        await using var database = new MigrationDatabase();
        await new DatabaseSchemaMigrator(DatabaseMigrations.Load().Take(5).ToArray()).UpdateAsync(database.ConnectionString);
        await database.Seed();
        var before = await database.Snapshot();
        var oldHistory = await database.Scalar("SELECT jsonb_agg(to_jsonb(m) ORDER BY version)::text FROM public.schema_migrations m");
        var updated = await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        Assert.Equal(1, updated.AppliedCount);
        Assert.False(updated.AdoptedLegacySchema);
        Assert.Equal(before, await database.Snapshot());
        Assert.Equal(oldHistory, await database.Scalar("SELECT jsonb_agg(to_jsonb(m) ORDER BY version)::text FROM public.schema_migrations m WHERE version<=5"));
    }

    [PostgresFact]
    public async Task Failed_migration_rolls_back_schema_data_and_history_and_can_be_retried()
    {
        await using var database = new MigrationDatabase();
        await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        await database.Seed();
        var before = await database.Snapshot();
        var broken = DatabaseMigrations.Load().Append(new SqlMigration(7, "007_failure.sql",
            "UPDATE public.accounts SET name='incorrect'; CREATE TABLE public.migration_probe(id integer); SELECT 1/0;")).ToArray();
        var error = await Assert.ThrowsAsync<PostgresException>(() => new DatabaseSchemaMigrator(broken).UpdateAsync(database.ConnectionString));
        Assert.Equal(PostgresErrorCodes.DivisionByZero, error.SqlState);
        Assert.Equal(before, await database.Snapshot());
        Assert.False((bool)(await database.Scalar("SELECT to_regclass('public.migration_probe') IS NOT NULL"))!);
        Assert.Equal(6L, await database.Scalar("SELECT count(*) FROM public.schema_migrations"));
        var corrected = DatabaseMigrations.Load().Append(new SqlMigration(7, "007_failure.sql", "CREATE TABLE public.migration_probe(id integer);")).ToArray();
        Assert.Equal(1, (await new DatabaseSchemaMigrator(corrected).UpdateAsync(database.ConnectionString)).AppliedCount);
        Assert.Equal(before, await database.Snapshot());
    }

    [PostgresTheory]
    [InlineData("checksum")]
    [InlineData("name")]
    [InlineData("gap")]
    [InlineData("newer")]
    public async Task Changed_or_incompatible_history_is_rejected_without_data_changes(string problem)
    {
        await using var database = new MigrationDatabase();
        await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        await database.Seed();
        var before = await database.Snapshot();
        if (problem == "checksum") await database.Execute("UPDATE public.schema_migrations SET checksum=repeat('0',64) WHERE version=2");
        if (problem == "name") await database.Execute("UPDATE public.schema_migrations SET name='changed.sql' WHERE version=2");
        if (problem == "gap") await database.Execute("DELETE FROM public.schema_migrations WHERE version=2");
        var migrator = problem == "newer" ? new DatabaseSchemaMigrator(DatabaseMigrations.Load().Take(5).ToArray()) : new();
        await Assert.ThrowsAsync<SchemaMigrationException>(() => migrator.UpdateAsync(database.ConnectionString));
        Assert.Equal(before, await database.Snapshot());
    }

    [PostgresTheory]
    [InlineData("partial")]
    [InlineData("column")]
    [InlineData("constraint")]
    [InlineData("rule")]
    [InlineData("index")]
    public async Task Incompatible_legacy_schema_is_not_silently_marked_as_applied(string problem)
    {
        await using var database = new MigrationDatabase();
        await database.CreateEmpty();
        foreach (var migration in DatabaseMigrations.Load().Take(problem == "partial" ? 1 : 5)) await database.Execute(migration.Sql);
        if (problem == "column") await database.Execute("ALTER TABLE public.accounts ALTER COLUMN name TYPE varchar(101)");
        if (problem == "constraint") await database.Execute("ALTER TABLE public.transactions DROP CONSTRAINT ck_transactions_amount");
        if (problem == "rule") await database.Execute("ALTER TABLE public.transactions DROP CONSTRAINT ck_transactions_amount; ALTER TABLE public.transactions ADD CONSTRAINT ck_transactions_amount CHECK (amount >= 0)");
        if (problem == "index") await database.Execute("DROP INDEX public.ix_transactions_user_date");
        await Assert.ThrowsAsync<SchemaMigrationException>(() => new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString));
        Assert.False((bool)(await database.Scalar("SELECT to_regclass('public.schema_migrations') IS NOT NULL"))!);
        Assert.False((bool)(await database.Scalar("SELECT to_regclass('public.ix_transactions_user_date_id') IS NOT NULL"))!);
        Assert.Equal(0L, await database.Scalar("SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'pf_schema_check_%'"));
    }

    [PostgresFact]
    public async Task Concurrent_updates_are_serialized_and_apply_each_version_once()
    {
        await using var database = new MigrationDatabase();
        await database.CreateEmpty();
        var updates = await Task.WhenAll(new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString), new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString));
        Assert.Equal(new[] { 0, 6 }, updates.Select(r => r.AppliedCount).Order().ToArray());
        Assert.Equal(6L, await database.Scalar("SELECT count(*) FROM public.schema_migrations"));
    }

    [PostgresFact]
    public async Task Cancellation_rolls_back_pending_migration_and_releases_the_lock()
    {
        await using var database = new MigrationDatabase();
        await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString);
        await database.Seed();
        var before = await database.Snapshot();
        var slow = DatabaseMigrations.Load().Append(new SqlMigration(7, "007_cancel.sql", "UPDATE public.accounts SET name='cancelled'; SELECT pg_sleep(10);")).ToArray();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DatabaseSchemaMigrator(slow).UpdateAsync(database.ConnectionString, cancellation.Token));
        Assert.Equal(before, await database.Snapshot());
        Assert.Equal(6L, await database.Scalar("SELECT count(*) FROM public.schema_migrations"));
        Assert.Equal(0, (await new DatabaseSchemaMigrator().UpdateAsync(database.ConnectionString)).AppliedCount);
    }

    private sealed class MigrationDatabase : IAsyncDisposable
    {
        private readonly string name = "personal_finance_migration_test_" + Guid.NewGuid().ToString("N");
        private readonly NpgsqlConnectionStringBuilder options = new(Environment.GetEnvironmentVariable("PERSONAL_FINANCE_TEST_DB")) { Pooling = false };
        public string ConnectionString => new NpgsqlConnectionStringBuilder(options.ConnectionString) { Database = name }.ConnectionString;

        public async Task CreateEmpty()
        {
            await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(options.ConnectionString) { Database = "postgres" }.ConnectionString);
            await admin.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<object?> Scalar(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        public async Task Execute(string sql) => _ = await Scalar(sql);

        public Task Seed() => Execute("""
            INSERT INTO public.users(id,email,display_name,password,created_at)
            VALUES ('10000000-0000-0000-0000-000000000001','migration@example.invalid','Миграция','test-hash','2026-12-01T00:00:00Z');
            INSERT INTO public.accounts(id,user_id,name,opening_balance) VALUES
            ('20000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000001','Сбережения',100.25);
            INSERT INTO public.categories(id,user_id,name,type) VALUES
            ('30000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000001','Покупки',1);
            INSERT INTO public.transactions(id,user_id,request_id,account_id,category_id,type,amount,operation_date,comment) VALUES
            ('40000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000001','50000000-0000-0000-0000-000000000001',
             '20000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000001',1,25.01,'2026-12-01','Сохранить при обновлении');
            INSERT INTO public.budgets(user_id,category_id,year,month,spending_limit) VALUES
            ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000001',2026,12,50.50);
            """);

        public async Task<string> Snapshot()
        {
            var rows = new List<string>();
            foreach (var table in new[] { "users", "accounts", "categories", "transactions", "budgets" })
                rows.Add((string)(await Scalar($"SELECT jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text)::text FROM public.{table} t"))!);
            return string.Join("\n", rows);
        }

        public async ValueTask DisposeAsync()
        {
            await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(options.ConnectionString) { Database = "postgres" }.ConnectionString);
            await admin.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
