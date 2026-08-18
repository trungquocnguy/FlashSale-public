using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{

    public void Configure(EntityTypeBuilder<Campaign> builder)
    {
        // 1. Table name
        builder.ToTable("campaigns");

        // 2. Primary key
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasColumnName("id");

        // 3. Name
        builder.Property(c => c.Name)
            .IsRequired()
            .HasMaxLength(200)
            .HasColumnName("name");

        // 4. Status - lưu dạng string trong database
        builder.Property(c => c.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("status")
            .IsRequired();

        // 5. Price
        builder.Property(c => c.Price)
            .HasPrecision(18, 2)
            .HasColumnName("price");

        // 6. Các int columns - chủ yếu đặt column name
        builder.Property(c => c.InitialStock).HasColumnName("initial_stock");
        builder.Property(c => c.MaxPerUser).HasColumnName("max_per_user");
        builder.Property(c => c.ShardCount).HasColumnName("shard_count");

        // 7. DateTimeOffset columns
        builder.Property(c => c.StartsAt).HasColumnName("starts_at");
        builder.Property(c => c.EndsAt).HasColumnName("ends_at");
        builder.Property(c => c.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()"); // Sử dụng hàm của PostgreSQL để set default value
    }
}
