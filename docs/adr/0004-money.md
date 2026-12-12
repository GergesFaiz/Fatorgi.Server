# 4. Money is a whole number of piasters

Status: accepted, 2026-12-12

Amounts are `bigint` piasters in Postgres, `long` in C# and `int` in Dart (plans and payments already
were). No floating point anywhere money is added up. Quantities and weights, when they come to the
server, are `numeric(18,3)`.
