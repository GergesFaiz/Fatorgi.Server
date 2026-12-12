# 3. Shops kept apart by an EF Core query filter

Status: accepted, 2026-12-12

Every shop-owned entity implements `IShopScoped`; a named EF Core 10 filter (`Shop`) limits queries to
the caller's shop, set once per request from the caller's membership. Code that must see every shop
(sign-in, the provider's admin screen, the Paymob webhook) opts out by name. Tests check that one shop
cannot read, register or license another shop's devices.

The server holds no shop business data today (it stays on devices and in Google Drive), so Postgres
row level security is not added yet. If shop data moves to the server (multi-device sync), add RLS on
those tables as a second line, with the app connecting as a role that does not own them.
