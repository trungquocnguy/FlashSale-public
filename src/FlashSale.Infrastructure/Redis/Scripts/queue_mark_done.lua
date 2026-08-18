-- queue_mark_done.lua
-- Atomic + IDEMPOTENT: chỉ INCR queue:done khi correlationId này chưa được đếm.
--
-- Vì sao cần marker: MassTransit retry 3 lần trên CÙNG một delivery (UseMessageRetry),
-- và broker còn redeliver lại khi worker crash giữa đường. Một `INCR` trần sẽ đếm
-- một message tới 4+ lần → done vượt seq → depth = seq - done âm → QueueDepthMiddleware
-- ngừng shed đúng lúc cần shed nhất. Over-count còn hại hơn under-count.
--
-- KEYS[1] = queue:done:{campaignId}
-- KEYS[2] = queue:done:mark:{campaignId}:{correlationId}
-- ARGV[1] = TTL (giây) của marker
-- Returns: giá trị done mới nếu vừa đếm; -1 nếu message này đã được đếm trước đó

if redis.call('SET', KEYS[2], '1', 'NX', 'EX', ARGV[1]) then
    return redis.call('INCR', KEYS[1])
end

return -1
