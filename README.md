# Fatorgi.Server

The backend of Fatorgi (POS and invoicing for Egyptian shops). It replaces the Supabase project:
accounts, shops and staff, devices, signed licenses, Paymob billing and the provider's admin screen.
Shop data (bills, stock, ...) stays on each device and in the owner's Google Drive, as today.

ASP.NET Core on .NET 10 (LTS, supported to November 2028), PostgreSQL, EF Core.

## Run it

```bash
cp .env.example .env            # then fill JWT_SIGNING_KEY and LICENSE_PRIVATE_KEY
docker compose up --build       # API on http://localhost:8080, OpenAPI at /openapi/v1.json
```

Production (one server in Egypt, HTTPS, daily backups): `docs/DEPLOY.md`.

Without Docker: Postgres running locally, then

```bash
dotnet tool restore
dotnet user-secrets --project src/Fatorgi.Api set Jwt:SigningKey "$(openssl rand -base64 32)"
dotnet user-secrets --project src/Fatorgi.Api set License:PrivateKey "<base64 PKCS#8 Ed25519>"
dotnet ef database update -p src/Fatorgi.Api
dotnet run --project src/Fatorgi.Api
```

With no `Smtp:Host` the emailed codes are written to the log (development only).

## Test it

```bash
dotnet test        # needs Postgres; FATORGI_TEST_DB overrides "Host=localhost;Username=postgres;Password=pg"
```

Each test class gets its own fresh database and runs the real app against it.

## Layout

| Path | What |
|---|---|
| `src/Fatorgi.Api/Modules/Identity` | Sign-up with emailed codes, sign-in, rotating refresh tokens, bans, the provider's email switch |
| `src/Fatorgi.Api/Modules/Shops` | Shops, the shop profile, devices and their codes, staff invites |
| `src/Fatorgi.Api/Modules/Licensing` | Ed25519-signed offline licenses (same key and format as before) |
| `src/Fatorgi.Api/Modules/Billing` | Plans, Paymob checkout and webhook, subscription extensions |
| `src/Fatorgi.Api/Modules/Admin` | The provider's subscriptions screen |
| `src/Fatorgi.Api/Common` | Who is calling (`Caller`), access rules (`Need`), error format |
| `tools/Fatorgi.Migrate` | Copies everything from Supabase; safe to re-run |
| `docs/` | API map from Supabase calls, cutover runbook, decisions |

## Secrets

| Setting | What |
|---|---|
| `ConnectionStrings:Fatorgi` | Postgres |
| `Jwt:SigningKey` | Base64, 32+ bytes |
| `License:PrivateKey` | The `LICENSE_PRIVATE_KEY` the Supabase `license` function used. Same key = licenses already on devices keep verifying |
| `Smtp:Host/Port/User/Password/From` | Mail for sign-up and staff codes |
| `Paymob:SecretKey/PublicKey/IntegrationIds/HmacSecret/PublicBaseUrl` | Unified Checkout. Or `ApiKey` + `IframeId` for the classic iframe |
| `Sentry:Dsn` | Optional |

Never commit them. Use user-secrets locally and the host's secret store in production.

## Make yourself the provider

```sql
insert into identity.platform_admins (user_id, created_at)
select id, now() from identity.users where normalized_email = upper('you@example.com');
```
