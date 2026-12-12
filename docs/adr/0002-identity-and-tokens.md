# 2. ASP.NET Core Identity with our own short JWTs and rotating refresh tokens

Status: accepted, 2026-12-12

Only our app signs in, so a full OpenID Connect server (OpenIddict, Keycloak) adds parts without a
need. Access tokens last 15 minutes; refresh tokens are random, stored hashed, work once, and a reused
one ends its whole family. Bans, suspensions and expiry are read from the database on every call, so
they apply at once even with a live access token.

Supabase stored bcrypt hashes. The password hasher accepts them and re-hashes on the next sign-in, so
nobody resets their password. Sign-up and staff invites keep the emailed-code flow (6 digits, 10
minutes, 5 tries, one per minute). Revisit OpenIddict if third parties ever call the API.
