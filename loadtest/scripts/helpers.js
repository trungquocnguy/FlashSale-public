/**
 * loadtest/scripts/helpers.js — shared k6 utilities for the FlashSale load tests.
 *
 * Exports (task 10.3): `enqueue` and `uuid`, used by smoke.js / load.js / stress.js.
 * Also exports `generateJwt`, `requireCampaignId`, `BASE_URL`, and the custom metrics.
 *
 * ─────────────────────────────────────────────────────────────────────────────
 * THE SINGLE MOST IMPORTANT DECISION IN THESE SCRIPTS — what counts as a failure.
 * ─────────────────────────────────────────────────────────────────────────────
 * `POST /api/campaigns/{id}/queue` legitimately returns, under load:
 *   200  queued / reserved / duplicate   → success
 *   429  rate-limited                     → the system is SUPPOSED to shed here
 *   503  queue_full / degraded_*          → queue-depth guard / Redis-down fallback
 *   410  sold_out                         → campaign ran out of stock
 * All four are DESIGNED behaviour. k6 marks every 4xx/5xx as a failure by default,
 * so a naive script would report a huge `http_req_failed` rate for behaviour that
 * is exactly what PRD:543-548 asks for. We therefore tell k6 that 200/410/429/503
 * are "expected" via `http.setResponseCallback(...)` below — so `http_req_failed`
 * counts only REAL errors (500, connection refused, timeout). We ALSO track a
 * custom `real_errors` Rate on the same definition, so the PRD "error rate < 1%"
 * exit criterion measures genuine failures, not intentional throttling.
 *
 * ─────────────────────────────────────────────────────────────────────────────
 * SINGLE-HOST RATE-LIMIT ARTIFACT — read before running load.js / stress.js.
 * ─────────────────────────────────────────────────────────────────────────────
 * All k6 traffic comes from ONE host, so the per-IP tier (default 20 req/s,
 * `RateLimit:Ip:*`) trips almost immediately and the run ends up measuring the
 * rate limiter instead of the enqueue pipeline. Rate limiting + queue-depth
 * shedding are ENABLED by default in the Development/Production environments and
 * DISABLED under the `Testing` environment (group 5, `ThrottlingOptions`).
 *
 * For a meaningful 1,000-concurrent run against a locally-run Api, start it with
 * rate limiting turned off but keep the queue-depth guard on (a 503 queue_full is
 * an acceptable, correctness-preserving response):
 *
 *   ASPNETCORE_ENVIRONMENT=Development \
 *   Throttling__RateLimit__Enabled=false \
 *   Throttling__QueueDepth__Enabled=true \
 *   dotnet run --project src/FlashSale.Api
 *
 * Alternatively, leave rate limiting on but raise the per-IP ceiling so a single
 * generator host is not throttled (keeps the per-user 3-req/10s tier honest —
 * harmless here because every iteration mints a fresh user id):
 *
 *   RateLimit__Ip__MaxRequests=100000 dotnet run --project src/FlashSale.Api
 *
 * The smoke test (10 VUs, ~10 req/s, fresh user per iteration) stays under the
 * 20 req/s per-IP tier, so it runs against a plain Development Api unchanged.
 *
 * ─────────────────────────────────────────────────────────────────────────────
 * REQUIRED / OPTIONAL ENV VARS
 * ─────────────────────────────────────────────────────────────────────────────
 *   CAMPAIGN_ID   (required)  the campaign to enqueue against. Campaigns are
 *                             seed-SQL created this milestone (scripts/seed-campaign.sql;
 *                             POST /api/admin/campaigns is deferred to Phase 3), so obtain
 *                             an ACTIVE campaign id from the DB, e.g.:
 *                               docker compose exec -T postgres psql -U flashsale -d flashsale \
 *                                 -c "SELECT id FROM campaigns WHERE status='Active' LIMIT 1;"
 *                             then activate/seed stock via POST /api/campaigns/{id}/activate.
 *   BASE_URL      (optional)  Api base URL. Default http://localhost:5025
 *                             (from src/FlashSale.Api/Properties/launchSettings.json).
 *   JWT_SECRET    (optional)  HS256 signing key. Defaults to the committed dev value
 *   JWT_ISSUER    (optional)  in src/FlashSale.Api/appsettings.json. Override via env so a
 *   JWT_AUDIENCE  (optional)  non-dev signing secret is never hardcoded into a committed script.
 *
 * There is no user table (auth is out of scope per PRD:683), so these scripts mint
 * their own JWTs signed with the dev secret. userId is carried in the `sub` claim,
 * which the Api reads as ClaimTypes.NameIdentifier / "sub".
 */
import http from 'k6/http';
import { check } from 'k6';
import { Rate, Counter } from 'k6/metrics';
import encoding from 'k6/encoding';
import crypto from 'k6/crypto';

// Dev fallbacks mirror src/FlashSale.Api/appsettings.json (Jwt section). Override
// with env vars so a production signing secret never lives in a committed script.
const JWT_SECRET = __ENV.JWT_SECRET || 'this-is-a-256-bit-secret-key-for-dev-only-replace-in-prod-!!!!';
const JWT_ISSUER = __ENV.JWT_ISSUER || 'flashsale-dev';
const JWT_AUDIENCE = __ENV.JWT_AUDIENCE || 'flashsale-api';

export const BASE_URL = __ENV.BASE_URL || 'http://localhost:5025';

// Statuses the enqueue path is DESIGNED to return under load. Anything else
// (500, 0/network error, timeout) is a real failure.
export const EXPECTED_STATUSES = [200, 410, 429, 503];

// Align k6's built-in http_req_failed with the contract above: throttling and
// sold-out are not failures. Set once at init; applies to every request.
http.setResponseCallback(http.expectedStatuses(200, 410, 429, 503));

// Custom metrics. `real_errors` is the one the PRD "error rate < 1%" threshold
// keys off; the counters make a run diagnosable (how much was shed vs sold out).
export const realErrors = new Rate('real_errors');
export const throttledResponses = new Counter('throttled_responses'); // 429 + 503
export const soldOutResponses = new Counter('sold_out_responses');     // 410
export const queuedResponses = new Counter('queued_responses');        // 200

function base64UrlEncode(input) {
  return encoding
    .b64encode(input, 'std')
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
}

/**
 * Mint an HS256 JWT the Api will accept: iss/aud must match appsettings.json and
 * ValidateLifetime is on (ClockSkew=0), so exp must be in the future.
 */
export function generateJwt(userId, role = 'user') {
  const header = { alg: 'HS256', typ: 'JWT' };
  const now = Math.floor(Date.now() / 1000);
  const payload = {
    sub: userId,
    role,
    iss: JWT_ISSUER,
    aud: JWT_AUDIENCE,
    iat: now,
    exp: now + 3600,
    jti: `k6-${userId}-${now}`,
  };

  const headerB64 = base64UrlEncode(JSON.stringify(header));
  const payloadB64 = base64UrlEncode(JSON.stringify(payload));
  const signingInput = `${headerB64}.${payloadB64}`;
  const signature = crypto.hmac('sha256', JWT_SECRET, signingInput, 'base64rawurl');
  return `${signingInput}.${signature}`;
}

/** RFC 4122 v4 uuid — the Api parses userId as a Guid, so this must be a real uuid. */
export function uuid() {
  return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => {
    const r = (Math.random() * 16) | 0;
    const v = c === 'x' ? r : (r & 0x3) | 0x8;
    return v.toString(16);
  });
}

/** Fail loudly instead of hitting /api/campaigns/undefined/queue. Call from setup(). */
export function requireCampaignId() {
  const id = __ENV.CAMPAIGN_ID;
  if (!id) {
    throw new Error(
      'CAMPAIGN_ID env var is required. Get an ACTIVE campaign id from Postgres:\n' +
        "  docker compose exec -T postgres psql -U flashsale -d flashsale -c \"SELECT id FROM campaigns WHERE status='Active' LIMIT 1;\"\n" +
        'then run:  CAMPAIGN_ID=<uuid> k6 run <script>.js'
    );
  }
  return id;
}

/**
 * The enqueue hot path. Posts to the queue endpoint with a freshly minted JWT for
 * `userId`, records the outcome into the custom metrics, and returns the response.
 */
export function enqueue(baseUrl, campaignId, userId) {
  const token = generateJwt(userId);
  const res = http.post(`${baseUrl}/api/campaigns/${campaignId}/queue`, null, {
    headers: {
      Authorization: `Bearer ${token}`,
      'Content-Type': 'application/json',
    },
    tags: { endpoint: 'queue' },
  });

  check(res, {
    'enqueue: status is expected (200/410/429/503)': (r) => EXPECTED_STATUSES.includes(r.status),
  });

  const isRealError = !EXPECTED_STATUSES.includes(res.status);
  realErrors.add(isRealError);
  if (res.status === 429 || res.status === 503) {
    throttledResponses.add(1);
  } else if (res.status === 410) {
    soldOutResponses.add(1);
  } else if (res.status === 200) {
    queuedResponses.add(1);
  }

  return res;
}
