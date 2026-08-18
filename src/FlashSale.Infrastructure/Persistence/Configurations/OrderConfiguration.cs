using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{

    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("orders");

        builder.HasKey(o => o.Id);
        builder.Property(o => o.Id).HasColumnName("id");

        builder.Property(o => o.UserId).HasColumnName("user_id");
        builder.Property(o => o.CampaignId).HasColumnName("campaign_id");

        builder.Property(o => o.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("status")
            .IsRequired();

        builder.Property(o => o.LockedPrice)
            .HasPrecision(18, 2)
            .HasColumnName("locked_price");

        builder.Property(o => o.ExpiresAt).HasColumnName("expires_at");
        builder.Property(o => o.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()");

        // Phase 2 — payment extension + final timestamps
        builder.Property(o => o.Extended)
            .HasColumnName("extended")
            .HasDefaultValue(false);

        builder.Property(o => o.ConfirmedAt).HasColumnName("confirmed_at").IsRequired(false);
        builder.Property(o => o.CancelledAt).HasColumnName("cancelled_at").IsRequired(false);

        builder.Property(o => o.CancelReason)
            .HasMaxLength(500)
            .HasColumnName("cancel_reason")
            .IsRequired(false);

        builder.Property(o => o.PaymentAttemptCount)
            .HasColumnName("payment_attempt_count")
            .HasDefaultValue(0);

        builder.Property(o => o.FromWaitlist)
            .HasColumnName("from_waitlist")
            .HasDefaultValue(false);

        // Nullable, KHÔNG default: order tạo trước migration này thật sự không biết shard nào
        // đã bị trừ, và một default 0 sẽ là lời khẳng định sai — rollback sẽ cộng stock vào
        // shard 0 cho mọi order cũ. NULL để đường rollback fallback về shard hash (hành vi cũ).
        builder.Property(o => o.StockShardId)
            .HasColumnName("stock_shard_id");

        // FK: orders -> campaigns
        builder.HasOne<Campaign>()
            .WithMany()
            .HasForeignKey(o => o.CampaignId)
            .OnDelete(DeleteBehavior.Restrict);

        // Index 1 - UNIQUE contraint chống duplicate order
        builder.HasIndex(o => new { o.UserId, o.CampaignId })
            .IsUnique();

        // Index 2 - Partial index cho expiry check (Phase 2)
        builder.HasIndex(o => new
            {
                o.Status,
                o.ExpiresAt
            })
            .HasFilter("status IN ('Reserved', 'Paying')");

        builder.HasIndex(o => new { o.CampaignId, o.Status });
    }
}
