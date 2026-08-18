-- loadtest/sql/verify_no_oversell.sql
--
-- Verify the zero-oversell invariant: confirmed orders must not exceed initial stock
-- for any campaign. Run this after every load/stress test to prove correctness
-- (Phase-2_Manual.md:1262-1269).
--
-- "Confirmed" in this codebase means status IN ('Reserved', 'Paying', 'Confirmed') —
-- all three hold a stock slot. 'Cancelled' does not.
--
-- OrderStatus is stored as the enum NAME string (HasConversion<string>() in
-- OrderConfiguration.cs), verified against live Postgres:
--   SELECT DISTINCT status FROM orders; → 'Reserved', 'Confirmed'
-- so the literal string comparison matches what EF writes, not an integer.
--
-- Run:
--   docker compose exec -T postgres psql -U flashsale -d flashsale \
--     -f loadtest/sql/verify_no_oversell.sql
--
-- or inline:
--   docker compose exec -T postgres psql -U flashsale -d flashsale \
--     -c "$(cat loadtest/sql/verify_no_oversell.sql)"

\echo '━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━'
\echo 'Zero-oversell verification — confirmed_orders MUST be <= initial_stock for ALL campaigns'
\echo '━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━'

SELECT
  c.id AS campaign_id,
  c.name AS campaign_name,
  c.initial_stock,
  COUNT(*) FILTER (WHERE o.status IN ('Reserved', 'Paying', 'Confirmed')) AS confirmed_orders,
  COUNT(*) FILTER (WHERE o.status = 'Reserved') AS reserved,
  COUNT(*) FILTER (WHERE o.status = 'Paying') AS paying,
  COUNT(*) FILTER (WHERE o.status = 'Confirmed') AS confirmed,
  COUNT(*) FILTER (WHERE o.status = 'Cancelled') AS cancelled,
  CASE
    WHEN COUNT(*) FILTER (WHERE o.status IN ('Reserved', 'Paying', 'Confirmed')) <= c.initial_stock
    THEN '✓ PASS'
    ELSE '✗ OVERSELL DETECTED'
  END AS result
FROM campaigns c
LEFT JOIN orders o ON o.campaign_id = c.id
GROUP BY c.id, c.name, c.initial_stock
ORDER BY confirmed_orders DESC;

\echo ''
\echo '━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━'
\echo 'If ANY row shows "✗ OVERSELL DETECTED", the load test FAILED the invariant.'
\echo 'If ALL rows show "✓ PASS", zero oversell is proven — the core correctness goal is met.'
\echo '━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━'
