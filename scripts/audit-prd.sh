#!/usr/bin/env bash
# Audit 28 mục có định danh trong PRD (P0×8, P1×12, P2×8) bằng chứng cứ trong repo.
#
# Vì sao có script này thay vì một bảng markdown: bảng markdown lạc hậu ngay khi code đổi và
# không ai biết. Script chạy lại được, nên "còn lại gì" luôn là câu trả lời từ trạng thái hiện
# tại chứ không phải từ ký ức của người viết tài liệu.
#
# CẢNH BÁO khi thêm check mới: `rg "Reconciliation"` từng cho DƯƠNG TÍNH GIẢ vì khớp một
# comment trong PaymentProcessingService, không phải một job thật. Mỗi check phải nhắm vào
# ARTIFACT (file, class, endpoint, registration), không nhắm vào chuỗi có thể xuất hiện trong
# comment. Nếu không chắc, kiểm bằng hai điều kiện AND.
#
# Chạy:  bash scripts/audit-prd.sh
cd "$(dirname "$0")/.." || exit 1

pass=0; fail=0
c(){ local id="$1" desc="$2"; shift 2
  if eval "$@" >/dev/null 2>&1; then printf "  %-6s ✓  %s\n" "$id" "$desc"; pass=$((pass+1))
  else printf "  %-6s ✗  %s\n" "$id" "$desc"; fail=$((fail+1)); fi
}
R(){ rg -q "$1" src/ -g '!obj' -g '!bin' 2>/dev/null; }
F(){ test -f "$1"; }
# Chỉ đếm khi chuỗi xuất hiện Ở NGOÀI comment (bỏ dòng bắt đầu bằng // hoặc ///)
CODE(){ rg -q --no-filename "$1" src/ -g '!obj' -g '!bin' 2>/dev/null \
        && rg --no-filename "$1" src/ -g '!obj' -g '!bin' 2>/dev/null \
           | grep -vE '^\s*(//|///|\*)' | grep -q .; }

echo "═══ P0 — an toàn dữ liệu (8) ═══"
c P0-1 "Zero oversell: Lua atomic + shard"  'F src/FlashSale.Infrastructure/Redis/RedisStockService.cs && CODE "ScriptEvaluateAsync"'
c P0-2 "Idempotency API (SET NX)"           'F src/FlashSale.Api/Middleware/IdempotencyMiddleware.cs'
c P0-3 "Idempotency Worker (UNIQUE)"        'rg -q "IsUnique" src/FlashSale.Infrastructure/Persistence/Configurations/OrderConfiguration.cs'
c P0-4 "JWT validate local"                 'CODE "AddJwtBearer"'
c P0-5 "Campaign status check → 410"        'F src/FlashSale.Api/Middleware/CampaignStatusMiddleware.cs'
c P0-6 "Graceful shutdown SIGTERM"          'F src/FlashSale.Infrastructure/Messaging/GracefulShutdownExtensions.cs'
c P0-7 "Health live + ready"                'CODE "MapHealthChecks"'
c P0-8 "Retry + DLQ backoff jitter"         'CODE "UseMessageRetry"'

echo ""
echo "═══ P1 — đúng đắn nghiệp vụ (12) ═══"
c P1-1  "SSE + Redis Pub/Sub backplane"     'F src/FlashSale.SseService/Services/RedisSubscriberHostedService.cs'
c P1-2  "queueToken reconnect"              'CODE "QueueTokenService|queueToken"'
c P1-3  "Whitelist priority"                'F src/FlashSale.Infrastructure/Redis/RedisWhitelistService.cs'
c P1-4  "Payment window extend 1 lần"       'CODE "TryExtend"'
c P1-5  "SAGA compensation"                 'CODE "RollbackStockAsync"'
c P1-6  "Circuit breaker (Polly)"           'CODE "CircuitBreaker"'
c P1-7  "Rate limit 3 tier fail-closed"     'F src/FlashSale.Infrastructure/Redis/InMemoryRateLimiter.cs'
c P1-8  "Queue depth guard dynamic"         'F src/FlashSale.Api/Middleware/QueueDepthMiddleware.cs'
c P1-9  "Waitlist FIFO cap 3 rounds"        'CODE "RoundCount"'
c P1-10 "Audit trail order transition"      'F src/FlashSale.Domain/Entities/OrderTransition.cs'
c P1-11 "Campaign state machine 7 state"    'CODE "CanTransitionTo" && rg -q "Paused" src/FlashSale.Domain/Enums/CampaignStatus.cs'
c P1-12 "Eligibility cache invalidation"    'CODE "userVersion|UserVersion"'

echo ""
echo "═══ P2 — vận hành / tự động hoá (8) ═══"
c P2-1 "Distributed tracing Jaeger"         'CODE "AddOtlpExporter"'
c P2-2 "Prometheus + Grafana"               'F monitoring/prometheus.yml && test $(ls monitoring/grafana/dashboards/*.json 2>/dev/null | wc -l) -ge 3'
c P2-3 "Alerting rules"                     'F monitoring/alerts.yml || F monitoring/rules.yml'
# P2-4/P2-5: nhắm ARTIFACT, không nhắm chuỗi — cả hai từng dương tính giả vì khớp comment.
c P2-4 "Reconciliation job (BackgroundService)" 'rg -lq "class.*Reconciliation.*Service" src/ -g "!obj" -g "!bin"'
c P2-5 "Post-sale report endpoint"          'rg -q "MapGet.*report" src/ -g "!obj" -g "!bin"'
c P2-6 "Config hot-reload"                  'CODE "IOptionsMonitor"'
c P2-7 "Scale down automation (K8s)"        'test -d helm -o -d k8s'
c P2-8 "Chaos testing"                      'test -d chaos -o -f docs/chaos-results.md'

echo ""
echo "════════════════════════════════════════"
printf "  %d/%d mục có bằng chứng · %d còn lại\n" "$pass" "$((pass+fail))" "$fail"
echo "  Chi tiết việc còn lại: docs/ROADMAP.md"
