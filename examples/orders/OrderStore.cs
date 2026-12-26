using Npgsql;

internal static class OrderStore
{
    internal static async Task<Guid> CheckAsync(string connectionString, string version, CancellationToken token)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        if (settings.Database != "orders" || string.IsNullOrEmpty(settings.Password) ||
            string.IsNullOrEmpty(settings.Username) || version is not ("v1" or "v2"))
            throw new InvalidOperationException();

        await using var db = new NpgsqlConnection(settings.ConnectionString);
        await db.OpenAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        if (version == "v2")
        {
            await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, transaction);
            await readOnly.ExecuteNonQueryAsync(token);
        }

        // The delivered account must be the dedicated database owner, without cluster roles.
        await using var identity = new NpgsqlCommand("""
            SELECT current_database() = 'orders' AND current_user = session_user
              AND current_user = $1 AND rolname ~ '^haby_a_[0-9a-f]{48}$'
              AND rolcanlogin AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members WHERE member = r.oid)
            FROM pg_catalog.pg_roles r JOIN pg_catalog.pg_database d ON d.datdba = r.oid
            WHERE d.datname = current_database() AND r.rolname = current_user
            """, db, transaction);
        identity.Parameters.AddWithValue(settings.Username);
        if (await identity.ExecuteScalarAsync(token) is not true)
            throw new InvalidOperationException();

        if (version == "v1")
        {
            // A restarted first image reuses the same order.
            await using var create = new NpgsqlCommand("""
                CREATE TABLE IF NOT EXISTS public.orders (reference text PRIMARY KEY, id uuid NOT NULL);
                INSERT INTO public.orders VALUES ('demo', gen_random_uuid()) ON CONFLICT (reference) DO NOTHING;
                """, db, transaction);
            await create.ExecuteNonQueryAsync(token);
        }

        await using var read = new NpgsqlCommand("SELECT id FROM public.orders WHERE reference = 'demo'", db, transaction);
        if (await read.ExecuteScalarAsync(token) is not Guid id || id == Guid.Empty)
            throw new InvalidOperationException();
        await transaction.CommitAsync(token);
        return id;
    }
}
