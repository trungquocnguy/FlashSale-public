-- rate_limit_sliding.lua
-- Sliding window rate limit bằng sorted set: score = timestamp (unix ms), member = id duy nhất.
-- Atomic trong MỘT lần EVAL — ZCARD rồi ZADD ở hai round trip riêng sẽ cho hai request
-- đồng thời cùng thấy count dưới limit và cùng được cho qua.
--
-- KEYS[1] = rate limit key (rl:user:{userId}:{campaignId} | rl:ip:{ip} | rl:global)
-- ARGV[1] = now (unix ms)
-- ARGV[2] = window (ms)
-- ARGV[3] = max requests trong window
-- ARGV[4] = member duy nhất cho request này (caller cấp — KHÔNG dùng math.random để
--           script deterministic, không phụ thuộc chế độ replication của Redis)
--
-- Returns: { allowed(0|1), remaining, retry_after_ms }

local key = KEYS[1]
local now = tonumber(ARGV[1])
local window_ms = tonumber(ARGV[2])
local max_requests = tonumber(ARGV[3])
local member = ARGV[4]

-- Dọn entry đã rơi ra khỏi window. Score == now - window_ms là vừa đúng hết hạn → xoá luôn.
redis.call('ZREMRANGEBYSCORE', key, '-inf', now - window_ms)

local current = redis.call('ZCARD', key)

if current >= max_requests then
  -- retry_after = thời gian còn lại đến khi entry CŨ NHẤT rơi ra khỏi window.
  -- Đây là "phần còn lại thực của window" mà header Retry-After phải mang (PRD:279, :658),
  -- không phải hằng số.
  local oldest = redis.call('ZRANGE', key, 0, 0, 'WITHSCORES')
  local retry_after = window_ms
  if #oldest >= 2 then
    retry_after = window_ms - (now - tonumber(oldest[2]))
    if retry_after < 0 then
      retry_after = 0
    end
  end

  -- KHÔNG ZADD và KHÔNG gia hạn TTL khi deny: request bị chặn không được tính là đã
  -- phục vụ, và client hammer liên tục không được phép giữ key sống mãi.
  return { 0, 0, retry_after }
end

redis.call('ZADD', key, now, member)
redis.call('PEXPIRE', key, window_ms)

return { 1, max_requests - current - 1, 0 }
