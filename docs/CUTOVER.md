# Moving from Supabase to Fatorgi.Server

Accounts are global (one sign-in for owner and staff), so the move is per app version, not per
shop: new app versions talk to the new server, old ones keep talking to Supabase until they update.
`tools/Fatorgi.Migrate` is re-run until no old version checks in, and never undoes what the new
server did (later end dates win, re-hashed passwords and new bans are kept).

1. **Host in Egypt.** Postgres with daily backups and point-in-time recovery, the API container
   behind HTTPS. Set the secrets in the README, using the same `LICENSE_PRIVATE_KEY` as Supabase.
2. **First copy.** `dotnet run --project tools/Fatorgi.Migrate -- "<supabase>" "<new>" --dry-run`, then
   without `--dry-run`. Sign in on a test device with a real account: same password, same device
   code, same subscription end.
3. **Paymob.** Point the transaction callback at `https://<host>/api/v1/billing/paymob/webhook`.
   Supabase's webhook stays deployed for payments already started there.
4. **Release the app version** that uses the new API (the Flutter adapter in the app repo).
5. **Keep copying** every hour (cron) while old versions still check in on the Supabase admin screen.
6. **Freeze Supabase** once none remain for 14 days (the license check-in period): turn off
   sign-ups there, run the copy one last time, and keep a final backup.
7. **Shut Supabase down** after 30 quiet days.

Rollback until step 6: the old app versions never stopped working, and a release of the previous
app version points everyone back to Supabase.
