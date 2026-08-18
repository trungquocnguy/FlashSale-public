using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class RegistrationConfiguration : IEntityTypeConfiguration<Registration>
{
    public void Configure(EntityTypeBuilder<Registration> builder)
    {
        builder.ToTable("registrations");

        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).HasColumnName("id");
        builder.Property(r => r.UserId).HasColumnName("user_id");
        builder.Property(r => r.CampaignId).HasColumnName("campaign_id");

        builder.Property(r => r.RegisteredAt)
            .HasColumnName("registered_at")
            .HasDefaultValueSql("NOW()");

        // FK tới Campaign only. Không có FK cho user_id — không có bảng user
        // (auth ngoài scope: PRD:683, HLD:53). userId là Guid lấy từ JWT claim.
        builder.HasOne<Campaign>()
            .WithMany()
            .HasForeignKey(r => r.CampaignId)
            .OnDelete(DeleteBehavior.Restrict);

        // Idempotency guard: chặn row thứ hai ngay cả khi hai request cùng vượt qua ExistsAsync.
        builder.HasIndex(r => new { r.UserId, r.CampaignId }).IsUnique();
    }
}
