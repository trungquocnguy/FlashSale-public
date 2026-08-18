-- queue_reserve_ticket.lua
-- Atomic: cấp số vé kế tiếp + đọc số message đã xử lý xong, trong MỘT round trip.
-- Đọc rời hai key sẽ cho ra cặp (ticket, done) lệch nhau về thời điểm → position sai.
-- KEYS[1] = queue:seq:{campaignId}
-- KEYS[2] = queue:done:{campaignId}
-- Returns: { ticket, done }

local ticket = redis.call('INCR', KEYS[1])
local done = tonumber(redis.call('GET', KEYS[2]) or '0')

return { ticket, done }
