-- stock_decrement.lua
-- Atomic stock decrement với cross-shard fallback (PRD DD-1)
--
-- KEYS[1..N] = stock:{campaignId}:shard:{0..N-1}  — ĐỦ mọi shard, theo đúng thứ tự index
-- ARGV[1]    = preferredIndex (1-based) — shard suy từ hash(userId), thử trước tiên
--
-- Returns: { remaining, shardIndex0Based }  khi trừ được
--          { -1, -1 }                        khi MỌI shard đều rỗng
--
-- Vì sao cần fallback: routing theo hash(userId) % shardCount là deterministic (DD-1 chọn
-- vậy để cùng user luôn hit cùng shard), nhưng nó KHÔNG biết shard nào còn hàng. Với
-- stock=1, shardCount=4 thì chỉ 1 shard có hàng và 75% người mua bị báo hết hàng oan.
-- Fallback biến "shard của tôi rỗng" thành "còn hàng ở đâu không", vẫn ưu tiên shard hash
-- trước nên phần lớn request đi đúng đường cũ.
--
-- Zero-oversell KHÔNG bị ảnh hưởng: toàn bộ script chạy atomic, và mỗi lần trừ vẫn là
-- GET-rồi-DECR trên đúng một key. Không có cửa sổ cho hai request cùng đọc một giá trị.

local shardCount = #KEYS
local preferred = tonumber(ARGV[1])

-- Thử một shard: trả remaining nếu trừ được, nil nếu shard rỗng/không tồn tại.
local function tryDecrement(index)
  local stock = tonumber(redis.call('GET', KEYS[index]))

  if stock == nil or stock <= 0 then
    return nil
  end

  local remaining = redis.call('DECR', KEYS[index])

  -- Không thể xảy ra trong Lua atomic, nhưng giữ lại: shard mang giá trị âm sẽ làm
  -- GetTotalStockAsync và check_sold_out.lua đếm sai.
  if remaining < 0 then
    redis.call('INCR', KEYS[index])
    return nil
  end

  return remaining
end

-- 1) Shard ưu tiên (hash routing) — đường đi của phần lớn request
local remaining = tryDecrement(preferred)
if remaining ~= nil then
  return { remaining, preferred - 1 }
end

-- 2) Fallback: quét các shard còn lại theo thứ tự index, bỏ qua shard đã thử.
--    Trần cứng shardCount nên không có khả năng quét vô hạn.
for i = 1, shardCount do
  if i ~= preferred then
    remaining = tryDecrement(i)
    if remaining ~= nil then
      return { remaining, i - 1 }
    end
  end
end

-- 3) Mọi shard rỗng → hết hàng thật
return { -1, -1 }
