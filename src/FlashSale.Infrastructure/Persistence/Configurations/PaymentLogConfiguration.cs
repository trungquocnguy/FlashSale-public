using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class PaymentLogConfiguration :  IEntityTypeConfiguration<PaymentLog>
{
    public void Configure(EntityTypeBuilder<PaymentLog> builder)
    {
        builder.ToTable("payment_logs");

        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).HasColumnName("id");

        builder.Property(p => p.OrderId).HasColumnName("order_id");

        builder.Property(p => p.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(100)
            .HasColumnName("idempotency_key");

        builder.Property(p => p.AttemptNumber).HasColumnName("attempt_number");

        builder.Property(p => p.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("status")
            .IsRequired();

        builder.Property(p => p.Amount)
            .HasPrecision(18, 2)
            .HasColumnName("amount");

        builder.Property(p => p.GatewayRef)
            .HasMaxLength(100)
            .HasColumnName("gateway_ref")
            .IsRequired(false);

        builder.Property(p => p.GatewayResponse)
            .HasColumnType("jsonb")
            .HasColumnName("gateway_response")
            .IsRequired(false);

        builder.Property(p => p.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()");

        builder.HasOne<Order>()
            .WithMany()
            .HasForeignKey(p => p.OrderId)
            .OnDelete(DeleteBehavior.Restrict);

        // Unique idempotency: cùng orderId+attemptNumber không bao giờ lặp
        builder.HasIndex(p => p.IdempotencyKey).IsUnique();
        builder.HasIndex(p => p.OrderId);
    }
}
