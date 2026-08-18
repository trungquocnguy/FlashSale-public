/**
 * loadtest/scripts/smoke.js — 10 VUs, 30s. Verifies the enqueue path works at all
 * before running load.js / stress.js (Phase-2_Manual.md:1228-1234).
 *
 * At 10 VUs sleeping 1s per iteration (~10 req/s from one host), this stays under
 * the default per-IP rate limit (20 req/s), so it can run unmodified against a
 * plain `dotnet run --project src/FlashSale.Api` under Development. See
 * helpers.js's top comment for the full throttling-config discussion.
 *
 * Run:
 *   CAMPAIGN_ID=<uuid> k6 run loadtest/scripts/smoke.js
 *   CAMPAIGN_ID=<uuid> BASE_URL=http://localhost:5025 k6 run loadtest/scripts/smoke.js
 */
import { sleep } from 'k6';
import { enqueue, uuid, requireCampaignId, BASE_URL } from './helpers.js';

export const options = {
  vus: 10,
  duration: '30s',
  thresholds: {
    // Real 5xx/errors only — 429/410/503 are pre-classified as expected by
    // http.setResponseCallback in helpers.js, so http_req_failed already
    // reflects genuine failures. real_errors is the same signal, explicitly.
    http_req_failed: ['rate < 0.01'],
    real_errors: ['rate < 0.01'],
    http_req_duration: ['p(95) < 500'],
  },
};

const CAMPAIGN_ID = __ENV.CAMPAIGN_ID;

export function setup() {
  requireCampaignId();
}

export default function () {
  const userId = uuid();
  enqueue(BASE_URL, CAMPAIGN_ID, userId);
  sleep(1);
}
