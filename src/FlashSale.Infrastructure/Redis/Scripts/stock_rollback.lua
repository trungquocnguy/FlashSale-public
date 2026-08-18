-- stock_rollback.lua
-- Atomic: INCR stock shard + reset SOLD_OUT if needed
-- KEYS[1] = stock:{campaignId}:shard:{n}
-- KEYS[2] = campaign:{campaignId}:status
-- Returns: 1 if SOLD_OUT was cleared, 0 otherwise

redis.call('INCR', KEYS[1])

local status = redis.call('GET', KEYS[2])
if status == 'SOLD_OUT' then
    redis.call('SET', KEYS[2], 'ACTIVE')
    return 1
end
return 0
