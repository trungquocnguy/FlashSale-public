#!/usr/bin/env bash
# Sinh lại scripts/migrations/001-schema.sql từ EF migrations.
#
# Vì sao dùng SQL script thay vì gọi `dotnet ef database update` trong container:
# image runtime là aspnet:8.0, KHÔNG có SDK, nên không chạy được `dotnet ef`. Ba lựa chọn
# còn lại và lý do loại:
#   - Cho service tự gọi Migrate() lúc startup: 3 instance Api sẽ đua nhau migrate cùng lúc.
#   - EF migrations bundle: ra một binary linux-x64 phải build riêng và commit vào repo.
#   - SQL script idempotent: chạy được bằng psql có sẵn trong postgres image, đọc được bằng
#     mắt khi cần review, và chạy lại nhiều lần vô hại. Chọn cách này.
#
# CHẠY LẠI script này mỗi khi thêm migration mới, rồi commit file .sql cùng migration.
set -euo pipefail

cd "$(dirname "$0")/.."

# Design-time DbContext factory không có, nên Program.cs được chạy để lấy DbContext — và nó
# đọc config eager. Cấp đủ 4 nhóm key để builder.Build() không throw. Giá trị không quan
# trọng (không có kết nối nào được mở), chỉ cần tồn tại.
export ConnectionStrings__Postgres="Host=localhost;Port=5432;Database=flashsale;Username=flashsale;Password=placeholder"
export Redis__ConnectionString="localhost:6379,abortConnect=false"
export RabbitMQ__Host=localhost
export RabbitMQ__Port=5672
export RabbitMQ__Username=guest
export RabbitMQ__Password=guest
export PaymentService__BaseUrl="http://localhost:5010"
export ASPNETCORE_ENVIRONMENT=Development

# --idempotent: mỗi migration được bọc trong `IF NOT EXISTS (SELECT ... FROM
# __EFMigrationsHistory)`, nên script chạy lại trên DB đã có schema là no-op. Đó là điều
# kiện để migrate service trong docker-compose khởi động lại được mà không lỗi.
dotnet ef migrations script --idempotent \
  --project src/FlashSale.Infrastructure \
  --startup-project src/FlashSale.Api \
  --output scripts/migrations/001-schema.sql

echo "→ scripts/migrations/001-schema.sql ($(wc -l < scripts/migrations/001-schema.sql) dòng)"
