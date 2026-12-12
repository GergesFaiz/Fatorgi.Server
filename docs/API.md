# From Supabase calls to the new API

Every call the app made to Supabase, and what replaces it. JSON is snake_case both ways.
Errors are `{"error": "<code>"}` with the same codes the Supabase functions returned.
Authenticated calls send `Authorization: Bearer <access_token>`.

| App today (Supabase) | New API |
|---|---|
| Edge function `sign-up` `{email, name}` | `POST /api/v1/auth/sign-up` → `{status: "code_sent"}` |
| `auth.verifyOtp(email, token, type: email)` | `POST /api/v1/auth/verify {email, code}` → tokens |
| `auth.updateUser(password)` after sign-up | `POST /api/v1/auth/password {password}` → new tokens (other sessions end) |
| `auth.signInWithPassword` | `POST /api/v1/auth/sign-in {email, password}` → tokens |
| Session refresh (automatic in supabase-dart) | `POST /api/v1/auth/refresh {refresh_token}`; each refresh token works once. Refused with 403 `banned` (disabled or deleted account) or 401 `invalid_refresh_token` (sign in again) |
| `auth.signOut` | `POST /api/v1/auth/sign-out {refresh_token}` |
| `auth.resetPasswordForEmail` | `POST /api/v1/auth/password-reset {email}` then `/password-reset/confirm {email, code, password}` |
| `rpc my_account_status` | `GET /api/v1/me/status` → `{status: active|banned|expired|deleted}` |
| `rpc my_profile` | `GET /api/v1/me/profile` → `{shop_id, shop_name, role, display_name, is_staff}` (404 `no_shop`) |
| `rpc am_platform_admin` | `GET /api/v1/me/platform-admin` → `{is_admin}` |
| `from('shops').select(id, name, subscription_ends_at)` | `GET /api/v1/shops` |
| `rpc create_shop(p_name, p_fingerprint)` | `POST /api/v1/shops {name, fingerprint}` → `{id}` |
| `rpc register_device(p_shop_id, p_name, p_fingerprint)` | `POST /api/v1/devices {shop_id, name, fingerprint}` → `{id, code}` (409 `device_limit`) |
| `from('devices').update(last_seen_at)` | `POST /api/v1/devices/{id}/seen` |
| Edge function `license {device_id}` | `POST /api/v1/license {device_id}` → `{token}` (404 `device_unknown`, 403 `device_revoked`) |
| `from('shops')` profile read / update | `GET` / `PATCH /api/v1/shops/current/profile` (owner only for PATCH) |
| `rpc subscription_status` | `GET /api/v1/shops/current/subscription` → `{ends_at, server_now}` |
| `rpc shop_staff` | `GET /api/v1/staff` |
| Edge function `create-staff {email, name, role}` | `POST /api/v1/staff` |
| Edge function `confirm-staff {email, code, password}` | `POST /api/v1/staff/confirm` → `{user_id, role}` |
| `rpc staff_set_banned` / `staff_remove` | `POST /api/v1/staff/{id}/ban {banned}` / `DELETE /api/v1/staff/{id}` |
| `from('plans')` / `from('payment_options')` | `GET /api/v1/billing/plans` / `GET /api/v1/billing/payment-options` (no sign-in needed) |
| Edge function `create-payment {plan_code}` | `POST /api/v1/billing/payments {plan_code}` → `{payment_id, checkout_url}` |
| Edge function `paymob-webhook` | `POST`/`GET /api/v1/billing/paymob/webhook` (set this URL in Paymob) |
| `rpc admin_list_shops` | `GET /api/v1/admin/shops` |
| `rpc admin_list_devices` | `GET /api/v1/admin/shops/{id}/devices` |
| `rpc admin_set_device_revoked` | `POST /api/v1/admin/devices/{id}/revoked {revoked}` |
| `rpc admin_set_max_devices` | `POST /api/v1/admin/shops/{id}/max-devices {max}` |
| `rpc admin_set_shop_suspended` | `POST /api/v1/admin/shops/{id}/suspended {suspended}` |
| `rpc admin_extend_subscription` | `POST /api/v1/admin/shops/{id}/extend {days, note}` → `{ends_at}` |
| `rpc admin_set_trial` / `admin_set_trial_enabled` | `POST /api/v1/admin/shops/{id}/trial {days, document_cap, enabled}` / `/trial-enabled {enabled}` |
| `rpc admin_set_shop_kind` | `POST /api/v1/admin/shops/{id}/kind {kind}` |
| `rpc admin_list_accounts` / `admin_set_account_banned` / `admin_delete_account` | `GET /api/v1/admin/accounts`, `POST .../{id}/banned {banned}`, `DELETE .../{id}` |

Tokens: `{access_token, refresh_token, expires_in, user_id}`. Access tokens last 15 minutes.
Bans, suspensions and expiry are checked on every call from the database, so they apply at once.
