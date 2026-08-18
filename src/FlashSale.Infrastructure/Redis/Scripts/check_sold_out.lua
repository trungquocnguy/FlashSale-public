-- check_sold_out.lua
-- Atomic: check all shard stock totals, set SOLD_OUT if all empty
-- KEYS[1..N-1] = stock:{campaignId}:shard:{0..N-2}
-- KEYS[N]      = campaign:{campaignId}:status  (last key)
-- Returns: 1 if campaign set to SOLD_OUT, 0 otherwise

local total = 0
for i = 1, #KEYS - 1 do
    local val = tonumber(redis.call('GET', KEYS[i]))
    if val ~= nil and val > 0 then
        total = total + val
    end
end

if total <= 0 then
    redis.call('SET', KEYS[#KEYS], 'SOLD_OUT')
    return 1
end
return 0
