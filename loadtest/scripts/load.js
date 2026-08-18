/**
 * loadtest/scripts/load.js — 1,000 concurrent VUs, ramp 30s / sustain 60s / ramp-down
 * 30s. This is the PRD Phase-2 exit-criteria run (PRD:433, Phase-2_Manual.md:1228-1234):
 * 1,000 concurrent, zero oversell, p99 < 500ms, error rate < 1%.
 * (Phase-3 targets — 100k concurrent, p99 < 200ms — are out of scope; not asserted here.)
 *
 * IMPORTANT — read helpers.js's top comment before running this against a
 * locally-run Api. All traffic originates from one host, so the default per-IP
 * rate limit (20 req/s) WILL dominate the result unless you either disable rate
 * limiting or raise the per-IP ceiling for the run:
 *
 *   Throttling__RateLimit__Enabled=false Throttling__QueueDepth__Enabled=true \
 *     dotnet run --project src/FlashSale.Api
 *
 * 429/410/503 are not counted as failures (see helpers.js) — they are designed
 * responses (rate-limited / sold-out / queue-full-or-degraded). Zero oversell is
 * NOT asserted by this script — it can only be checked from the server side,
 * against the database, after the run. See loadtest/sql/verify_no_oversell.sql
 * and the "Run" section below.
 *
 * Run:
 *   CAMPAIGN_ID=<uuid> k6 run loadtest/scripts/load.js
 *   CAMPAIGN_ID=<uuid> k6 run --out json=loadtest/results/load-$(date +%Y%m%dT%H%M%S).json \
 *     loadtest/scripts/load.js
 *
 * After the run, verify zero oversell:
 *   docker compose exec -T postgres psql -U flashsale -d flashsale \
 *     -f loadtest/sql/verify_no_oversell.sql
 */
import { enqueue, uuid, requireCampaignId, BASE_URL } from './helpers.js';

export const options = {
  scenarios: {
    burst: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '30s', target: 1000 },
        { duration: '60s', target: 1000 },
        { duration: '30s', target: 0 },
      ],
      gracefulRampDown: '30s',
    },
  },
  thresholds: {
    // PRD Phase-2 exit criteria, verbatim.
    http_req_duration: ['p(99) < 500'],
    real_errors: ['rate < 0.01'],
    // http_req_failed mirrors real_errors here because helpers.js pre-classifies
    // 200/410/429/503 as expected via http.setResponseCallback.
    http_req_failed: ['rate < 0.01'],
  },
};

const CAMPAIGN_ID = __ENV.CAMPAIGN_ID;

export function setup() {
  requireCampaignId();
}

export default function () {
  const userId = uuid();
  enqueue(BASE_URL, CAMPAIGN_ID, userId);
}
