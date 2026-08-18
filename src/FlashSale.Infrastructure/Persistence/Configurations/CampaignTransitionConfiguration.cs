using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class CampaignTransitionConfiguration : IEntityTypeConfiguration<CampaignTransition>
{
    public void Configure(EntityTypeBuilder<CampaignTransition> builder)
    {
        builder.ToTable("campaign_transitions");

        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasColumnName("id");
        builder.Property(c => c.CampaignId).HasColumnName("campaign_id");

        builder.Property(c => c.FromStatus)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("from_status")
            .IsRequired(false);

        builder.Property(c => c.ToStatus)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("to_status")
            .IsRequired();

        builder.Property(c => c.TriggeredBy)
            .HasMaxLength(50)
            .HasColumnName("triggered_by")
            .IsRequired();

        builder.Property(c => c.Reason)
            .HasMaxLength(500)
            .HasColumnName("reason")
            .IsRequired(false);

        builder.Property(c => c.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()");

        builder.HasOne<Campaign>()
            .WithMany()
            .HasForeignKey(c => c.CampaignId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(c => c.CampaignId);
    }
}