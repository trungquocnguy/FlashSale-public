#!/bin/bash

SOLUTION_ROOT="$(pwd)"

echo "=== FlashSale.Application ==="
dotnet add "$SOLUTION_ROOT/src/FlashSale.Application/FlashSale.Application.csproj" package FluentValidation
dotnet add "$SOLUTION_ROOT/src/FlashSale.Application/FlashSale.Application.csproj" package Microsoft.Extensions.Logging.Abstractions

echo "=== FlashSale.Infrastructure ==="
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package StackExchange.Redis
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Npgsql.EntityFrameworkCore.PostgreSQL
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Microsoft.EntityFrameworkCore
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Microsoft.EntityFrameworkCore.Design
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Serilog.Sinks.Console
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Serilog.Enrichers.Environment
dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package Serilog.Enrichers.Thread
# MassTransit.RabbitMQ — Phase 1b, bỏ comment khi cần
# dotnet add "$SOLUTION_ROOT/src/FlashSale.Infrastructure/FlashSale.Infrastructure.csproj" package MassTransit.RabbitMQ

echo "=== FlashSale.Api ==="
dotnet add "$SOLUTION_ROOT/src/FlashSale.Api/FlashSale.Api.csproj" package Serilog.AspNetCore
dotnet add "$SOLUTION_ROOT/src/FlashSale.Api/FlashSale.Api.csproj" package Swashbuckle.AspNetCore
dotnet add "$SOLUTION_ROOT/src/FlashSale.Api/FlashSale.Api.csproj" package Microsoft.AspNetCore.Authentication.JwtBearer
dotnet add "$SOLUTION_ROOT/src/FlashSale.Api/FlashSale.Api.csproj" package FluentValidation.AspNetCore

# FlashSale.Worker — Phase 1b, bỏ comment khi cần
# echo "=== FlashSale.Worker ==="
# dotnet add "$SOLUTION_ROOT/src/FlashSale.Worker/FlashSale.Worker.csproj" package MassTransit.RabbitMQ
# dotnet add "$SOLUTION_ROOT/src/FlashSale.Worker/FlashSale.Worker.csproj" package Serilog.AspNetCore

echo "=== FlashSale.UnitTests ==="
dotnet add "$SOLUTION_ROOT/tests/FlashSale.UnitTests/FlashSale.UnitTests.csproj" package NSubstitute
dotnet add "$SOLUTION_ROOT/tests/FlashSale.UnitTests/FlashSale.UnitTests.csproj" package FluentAssertions

echo "=== FlashSale.IntegrationTests ==="
dotnet add "$SOLUTION_ROOT/tests/FlashSale.IntegrationTests/FlashSale.IntegrationTests.csproj" package Testcontainers.PostgreSql
dotnet add "$SOLUTION_ROOT/tests/FlashSale.IntegrationTests/FlashSale.IntegrationTests.csproj" package Testcontainers.Redis
dotnet add "$SOLUTION_ROOT/tests/FlashSale.IntegrationTests/FlashSale.IntegrationTests.csproj" package Microsoft.AspNetCore.Mvc.Testing
dotnet add "$SOLUTION_ROOT/tests/FlashSale.IntegrationTests/FlashSale.IntegrationTests.csproj" package FluentAssertions
# Testcontainers.RabbitMq — Phase 1b
# dotnet add "$SOLUTION_ROOT/tests/FlashSale.IntegrationTests/FlashSale.IntegrationTests.csproj" package Testcontainers.RabbitMq

echo ""
echo "Done! Chạy 'dotnet restore' để xác nhận."
