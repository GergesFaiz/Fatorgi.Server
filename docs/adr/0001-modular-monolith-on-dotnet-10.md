# 1. One ASP.NET Core service on .NET 10, split by module

Status: accepted, 2026-12-12

One deployable service with a folder per module (Identity, Shops, Licensing, Billing, Admin), Minimal
APIs and EF Core on PostgreSQL. .NET 10 is the LTS release (supported to 14 Nov 2028); .NET 11 is STS
and ends on the same day, so it brings nothing here. Move to .NET 12 LTS when it ships.

Not microservices: one small team, one database transaction per request, one thing to deploy. Not
ABP: its learning curve and paid modules buy features we do not need. A module can be split out later
because each keeps to its own folder and tables.
