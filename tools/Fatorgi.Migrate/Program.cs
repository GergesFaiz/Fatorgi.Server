// Copies accounts, shops, devices, subscriptions and payments from the Supabase database into
// the new Fatorgi database. Safe to run again and again: while old app versions still talk to
// Supabase, each run brings over what changed there without undoing what the new server did.
//
//   dotnet run --project tools/Fatorgi.Migrate -- "<supabase connection>" "<fatorgi connection>"
//   add --dry-run to read and count without writing.
//
// The Supabase connection is the direct Postgres one (Dashboard > Connect > Session pooler),
// with a role that can read auth.users (postgres).
using Npgsql;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: Fatorgi.Migrate <supabase-connection> <fatorgi-connection> [--dry-run]");
    return 2;
}

var dryRun = args.Contains("--dry-run");
await using var source = new NpgsqlConnection(args[0]);
await using var target = new NpgsqlConnection(args[1]);
await source.OpenAsync();
await target.OpenAsync();
await using var tx = await target.BeginTransactionAsync();

var steps = new (string Name, string Read, string Write)[]
{
    // Passwords stay bcrypt; the server re-hashes each one at its owner's next sign-in. A hash
    // the new server already replaced, and bans set on the new server, are kept.
    ("accounts", """
        select u.id, lower(btrim(u.email)) as email, u.email_confirmed_at is not null as email_confirmed,
          nullif(u.encrypted_password, '') as password_hash,
          left(coalesce(u.raw_user_meta_data ->> 'name', ''), 100) as display_name,
          nullif(u.raw_app_meta_data ->> 'staff_shop_id', '')::uuid as staff_shop_id,
          nullif(u.raw_app_meta_data ->> 'staff_role', '') as staff_role,
          nullif(u.raw_app_meta_data ->> 'banned_by', '') as banned_by,
          u.banned_until as lockout_end, u.created_at, u.last_sign_in_at, u.deleted_at
        from auth.users u
        where u.email is not null and coalesce(u.is_anonymous, false) = false
        """, """
        insert into identity.users (id, email, normalized_email, user_name, normalized_user_name, email_confirmed,
          password_hash, display_name, staff_shop_id, staff_role, banned_by, lockout_end, lockout_enabled,
          created_at, last_sign_in_at, deleted_at, security_stamp, concurrency_stamp,
          phone_number_confirmed, two_factor_enabled, access_failed_count)
        values (@id, @email, upper(@email), @email, upper(@email), @email_confirmed,
          @password_hash, @display_name, @staff_shop_id, @staff_role, @banned_by, @lockout_end, true,
          @created_at, @last_sign_in_at, @deleted_at, gen_random_uuid()::text, gen_random_uuid()::text,
          false, false, 0)
        on conflict (id) do update set
          password_hash = case when identity.users.password_hash like '$2%' or identity.users.password_hash is null
                               then excluded.password_hash else identity.users.password_hash end,
          email_confirmed = identity.users.email_confirmed or excluded.email_confirmed,
          last_sign_in_at = greatest(identity.users.last_sign_in_at, excluded.last_sign_in_at),
          deleted_at = coalesce(identity.users.deleted_at, excluded.deleted_at)
        """),
    ("allowed emails", "select email, coalesce(note, '') as note, enabled, created_at from private.allowed_emails", """
        insert into identity.allowed_emails (email, note, enabled, created_at)
        values (@email, @note, @enabled, @created_at)
        on conflict (email) do nothing
        """),
    ("platform admins", "select user_id, created_at from private.platform_admins", """
        insert into identity.platform_admins (user_id, created_at) values (@user_id, @created_at)
        on conflict (user_id) do nothing
        """),
    // The later end date wins on both sides: a renewal on either server is never lost.
    ("shops", """
        select id, name, owner_id, subscription_ends_at, created_at, business_type, business_type_at,
          gram_prices::text as gram_prices, gram_prices_at, max_devices, trial_ends_at, trial_document_cap, trial_enabled
        from public.shops
        """, """
        insert into public.shops (id, name, owner_id, subscription_ends_at, created_at, business_type, business_type_at,
          gram_prices, gram_prices_at, max_devices, trial_ends_at, trial_document_cap, trial_enabled)
        values (@id, @name, @owner_id, @subscription_ends_at, @created_at, @business_type, @business_type_at,
          @gram_prices::jsonb, @gram_prices_at, @max_devices, @trial_ends_at, @trial_document_cap, @trial_enabled)
        on conflict (id) do update set
          subscription_ends_at = greatest(public.shops.subscription_ends_at, excluded.subscription_ends_at),
          max_devices = greatest(public.shops.max_devices, excluded.max_devices),
          business_type = coalesce(public.shops.business_type, excluded.business_type),
          gram_prices = case when excluded.gram_prices_at > coalesce(public.shops.gram_prices_at, '-infinity')
                             then excluded.gram_prices else public.shops.gram_prices end,
          gram_prices_at = greatest(public.shops.gram_prices_at, excluded.gram_prices_at)
        """),
    ("members", """
        select shop_id, user_id, case when role = 'manager' then 'admin' else role end as role,
          coalesce(display_name, '') as display_name, created_at
        from public.shop_members
        """, """
        insert into public.shop_members (shop_id, user_id, role, display_name, created_at)
        values (@shop_id, @user_id, @role, @display_name, @created_at)
        on conflict (shop_id, user_id) do nothing
        """),
    ("devices", "select id, shop_id, code, name, fingerprint, last_seen_at, created_at, revoked_at from public.devices", """
        insert into public.devices (id, shop_id, code, name, fingerprint, last_seen_at, created_at, revoked_at)
        values (@id, @shop_id, @code, @name, @fingerprint, @last_seen_at, @created_at, @revoked_at)
        on conflict (id) do update set
          last_seen_at = greatest(public.devices.last_seen_at, excluded.last_seen_at),
          revoked_at = coalesce(public.devices.revoked_at, excluded.revoked_at)
        """),
    ("trial devices", "select fingerprint, shop_id, created_at from private.trial_devices", """
        insert into public.trial_devices (fingerprint, shop_id, created_at) values (@fingerprint, @shop_id, @created_at)
        on conflict (fingerprint) do nothing
        """),
    ("subscription events", """
        select id, shop_id, days, ends_at, coalesce(note, '') as note, created_by, created_at from private.subscription_events
        """, """
        insert into public.subscription_events (id, shop_id, days, ends_at, note, created_by, created_at)
        overriding system value
        values (@id, @shop_id, @days, @ends_at, @note, @created_by, @created_at)
        on conflict (id) do nothing
        """),
    ("plans", "select code, name_ar, name_en, days, price_piasters::bigint as price_piasters, max_devices, sort, active from public.plans", """
        insert into public.plans (code, name_ar, name_en, days, price_piasters, max_devices, sort, active)
        values (@code, @name_ar, @name_en, @days, @price_piasters, @max_devices, @sort, @active)
        on conflict (code) do nothing
        """),
    ("payment options", "select id, online_enabled, coalesce(wallet_number, '') as wallet_number, coalesce(whatsapp_number, '') as whatsapp_number, coalesce(updated_at, now()) as updated_at from public.payment_options", """
        insert into public.payment_options (id, online_enabled, wallet_number, whatsapp_number, updated_at)
        values (@id, @online_enabled, @wallet_number, @whatsapp_number, @updated_at)
        on conflict (id) do nothing
        """),
    ("payments", """
        select id, shop_id, plan_code, days, max_devices, amount_piasters::bigint as amount_piasters, status,
          paymob_intention_id, paymob_txn_id, created_by, created_at, settled_at, raw::text as raw
        from private.payments
        """, """
        insert into public.payments (id, shop_id, plan_code, days, max_devices, amount_piasters, status,
          paymob_intention_id, paymob_txn_id, created_by, created_at, settled_at, raw)
        values (@id, @shop_id, @plan_code, @days, @max_devices, @amount_piasters, @status,
          @paymob_intention_id, @paymob_txn_id, @created_by, @created_at, @settled_at, @raw::jsonb)
        on conflict (id) do update set
          status = case when public.payments.status = 'paid' then 'paid' else excluded.status end,
          paymob_txn_id = coalesce(public.payments.paymob_txn_id, excluded.paymob_txn_id),
          settled_at = coalesce(public.payments.settled_at, excluded.settled_at)
        """),
};

foreach (var (name, read, write) in steps)
{
    var rows = new List<Dictionary<string, object?>>();
    await using (var cmd = new NpgsqlCommand(read, source))
    await using (var reader = await cmd.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(row);
        }
    }

    var written = 0;
    if (!dryRun)
    {
        foreach (var row in rows)
        {
            await using var cmd = new NpgsqlCommand(write, target, tx);
            foreach (var (key, value) in row) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
            written += await cmd.ExecuteNonQueryAsync();
        }
    }
    Console.WriteLine($"{name,-20} read {rows.Count,6}  written {written,6}");
}

// Keep the event ids handed out by the new server above the copied ones.
if (!dryRun)
{
    await using var reset = new NpgsqlCommand(
        "select setval(pg_get_serial_sequence('public.subscription_events', 'id'), greatest((select max(id) from public.subscription_events), 1))",
        target, tx);
    await reset.ExecuteScalarAsync();
    await tx.CommitAsync();
}
Console.WriteLine(dryRun ? "dry run: nothing written" : "done");
return 0;
