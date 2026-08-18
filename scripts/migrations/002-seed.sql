-- Seed dev data. CHẠY SAU 001-schema.sql.
--
-- Trước đây file này (scripts/seed-campaign.sql) được mount vào
-- /docker-entrypoint-initdb.d/ của postgres. Đó là một lỗi thứ tự: initdb chạy trên database
-- RỖNG, trước khi bất kỳ migration nào tạo bảng `campaigns`, nên INSERT chắc chắn fail.
-- Nó chưa gây rắc rối chỉ vì schema vẫn được apply bằng tay qua `dotnet ef` sau đó, và
-- postgres bỏ qua lỗi trong initdb script mà không dừng container.
--
-- Trong docker-compose, file này được migrate service chạy sau 001, nên bảng đã tồn tại.

INSERT INTO campaigns (id, name, status, price, initial_stock, max_per_user, shard_count, starts_at, ends_at, created_at)
VALUES
    ('a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11',
     'Flash Sale iPhone',
     'Scheduled',
     999.00,
     100,
     1,
     4,
     NOW() + INTERVAL '1 hour',
     NOW() + INTERVAL '2 hours',
     NOW())
    ON CONFLICT DO NOTHING;

-- KHÔNG seed thêm campaign với status = 'Active': stock của một campaign sống ở Redis
-- (`stock:{id}:shard:{i}`), và key đó chỉ được tạo bởi InitializeStockAsync — thứ duy nhất
-- gọi nó là endpoint POST /api/admin/campaigns/{id}/activate. Một campaign Active chỉ trong
-- Postgres mà không qua endpoint đó sẽ có Redis GET trả nil cho mọi shard, và
-- DecrementStockAsync coi nil là rỗng → mọi request /queue nhận sold-out giả, dù cột
-- initial_stock nói còn hàng. Muốn có campaign Active để test, gọi /activate sau khi stack
-- lên — đừng seed status='Active' trực tiếp.
