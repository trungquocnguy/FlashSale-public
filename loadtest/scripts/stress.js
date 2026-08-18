/**
 * loadtest/scripts/stress.js — 3,000 VUs, one iteration each, burst inside 10s.
 * Finds the local breaking point (Phase-2_Manual.md:1228-1234); NOT a PRD exit
 * criterion. Success here means "the system stays up and answers", not any
 * latency/error-rate target — a wave of 429/503/410 is an ACCEPTABLE outcome,
 * exactly what the rate limiter and queue-depth guard exist to produce under a
 * burst this size. See helpers.js for why those statuses are not counted as
 * `real_errors`.
 *
 * A stock M-series laptop generates roughly 1,000-3,000 concurrent users before
 * k6 and the services start fighting over CPU (Phase-2_Manual.md mentor note) —
 * this is about verifying correctness under load, not benchmarking production
 * throughput.
 *
 * Run:
 *   CAMPAIGN_ID=<uuid> k6 run loadtest/scripts/stress.js
 *
 * After the run, verify zero oversell (a burst is still expected to never
 * oversell — that invariant does not relax just because the guard rails fired):
 *   docker compose exec -T postgres psql -U flashsale -d flashsale \
 *     -f loadtest/sql/verify_no_oversell.sql
 */
import { enqueue, uuid, requireCampaignId, BASE_URL } from './helpers.js';

export const options = {
  scenarios: {
    peak_burst: {
      executor: 'per-vu-iterations',
      vus: 3000,
      iterations: 1,
      maxDuration: '30s',
    },
  },
  thresholds: {
    // Stress: some 5xx/throttling is expected and fine. The only bar is that the
    // system doesn't fall over — i.e. genuinely unexpected failures (real_errors:
    // connection refused, timeout, 500) stay a minority of all requests.
    real_errors: ['rate < 0.3'],
  },
};

const CAMPAIGN_ID = __ENV.CAMPAIGN_ID;

export function setup() {
  requireCampaignId();
}

export default function () {
  enqueue(BASE_URL, CAMPAIGN_ID, uuid());
}
