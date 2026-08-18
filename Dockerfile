# Một Dockerfile cho cả 4 service. Chọn service bằng --build-arg SERVICE=<tên project>.
#
# Vì sao một file thay vì bốn: cả bốn host đều là Microsoft.NET.Sdk.Web, cùng
# Directory.Build.props, cùng global.json, cùng tập ProjectReference. Bốn file gần như giống
# nhau sẽ trôi khỏi nhau — sửa base image ở ba chỗ và quên chỗ thứ tư là lỗi im lặng, chỉ lộ
# ra khi một service chạy runtime khác ba service kia.
#
# Build:
#   docker build --build-arg SERVICE=FlashSale.Api -t flashsale-api .
#   docker build --build-arg SERVICE=FlashSale.Worker -t flashsale-worker .
#   docker build --build-arg SERVICE=FlashSale.SseService -t flashsale-sse .
#   docker build --build-arg SERVICE=FlashSale.PaymentService -t flashsale-payment .

# ─── Stage 1: build ────────────────────────────────────────────────────────────
# Tag 8.0 khớp global.json ("8.0.25", rollForward latestFeature). Pin theo major.minor thay
# vì chỉ "latest" để một bản .NET 9 mới ra không âm thầm đổi runtime dưới chân mình.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG SERVICE
WORKDIR /src

# Copy TRƯỚC những file quyết định dependency graph, restore, RỒI mới copy source.
# Layer restore chỉ bị invalidate khi csproj/props đổi — sửa một dòng code C# không phải
# tải lại toàn bộ NuGet.
COPY Directory.Build.props global.json ./
COPY src/FlashSale.Domain/FlashSale.Domain.csproj                 src/FlashSale.Domain/
COPY src/FlashSale.Application/FlashSale.Application.csproj       src/FlashSale.Application/
COPY src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj src/FlashSale.Infrastructure/
COPY src/FlashSale.Api/FlashSale.Api.csproj                       src/FlashSale.Api/
COPY src/FlashSale.Worker/FlashSale.Worker.csproj                 src/FlashSale.Worker/
COPY src/FlashSale.SseService/FlashSale.SseService.csproj         src/FlashSale.SseService/
COPY src/FlashSale.PaymentService/FlashSale.PaymentService.csproj src/FlashSale.PaymentService/

# Restore đúng project cần, không restore cả solution: solution kéo theo cả hai test project
# (Testcontainers, xUnit, FluentAssertions...) mà runtime image không bao giờ dùng.
RUN dotnet restore "src/${SERVICE}/${SERVICE}.csproj"

COPY src/ src/

# --no-restore: restore đã xong ở layer trên. Thiếu cờ này thì mọi lần sửa code đều
# restore lại, và cache ở trên thành vô nghĩa.
RUN dotnet publish "src/${SERVICE}/${SERVICE}.csproj" \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# ─── Stage 2: runtime ──────────────────────────────────────────────────────────
# aspnet, không phải sdk: image runtime ~110MB thay vì ~800MB, và không mang compiler
# vào môi trường chạy production.
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Chạy non-root. Image aspnet:8.0 đã có user "app" (uid 1654) sẵn — dùng nó thay vì tự
# useradd để không lệch khỏi convention của base image.
USER app

COPY --from=build --chown=app:app /app/publish .

# Cổng 8080, không phải 80: user non-root không bind được cổng < 1024.
# ASPNETCORE_URLS đặt ở đây thay vì trong code — src/ không hardcode cổng nào (đã kiểm),
# nên cấu hình cổng thuộc về deployment.
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true

# SERVICE là build-arg nên không còn tồn tại ở stage runtime — phải bake lại thành ENV để
# ENTRYPOINT dùng được. Không có dòng này thì ENTRYPOINT thấy chuỗi rỗng.
ARG SERVICE
ENV SERVICE_DLL=${SERVICE}.dll

# ENTRYPOINT dạng exec-array (["sh","-c",...]) không nội suy được ${SERVICE_DLL} —
# Docker chỉ expand biến ENV ở dạng shell string. Nên cần sh -c để expand tên file, NHƯNG
# "exec" bên trong khiến dotnet THAY THẾ tiến trình sh (execve, không fork) — dotnet trở
# thành PID 1 thật, không phải con của sh. Thiếu "exec" thì sh làm PID 1, nuốt SIGTERM, và
# graceful shutdown (PRD P0-6) của Worker không bao giờ nhận được signal để drain.
ENTRYPOINT ["sh", "-c", "exec dotnet /app/${SERVICE_DLL}"]
