using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class WaitlistConfiguration : IEntityTypeConfiguration<Waitlist>
{
    public void Configure(EntityTypeBuilder<Waitlist> builder)
    {
        builder.ToTable("waitlist");

        builder.HasKey(w => w.Id);
        builder.Property(w => w.Id).HasColumnName("id");
        builder.Property(w => w.UserId).HasColumnName("user_id");
        builder.Property(w => w.CampaignId).HasColumnName("campaign_id");

        builder.Property(w => w.RegisteredAt)
            .HasColumnName("registered_at")
            .HasDefaultValueSql("NOW()");
        builder.Property(w => w.NotifiedAt)
            .HasColumnName("notified_at").IsRequired(false);

        builder.Property(w => w.RoundCount)
            .HasColumnName("round_count")
            .HasDefaultValue(0);

        builder.Property(w => w.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("status")
            .IsRequired();

        builder.HasOne<Campaign>()
            .WithMany()
            .HasForeignKey(w => w.CampaignId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(w => new { w.UserId, w.CampaignId }).IsUnique();

        // FIFO query index (partial filter)
        builder.HasIndex(w => new { w.CampaignId, w.RegisteredAt })
            .HasFilter("status = 'Waiting'");

        // (campaign_id, round_count) WHERE status='WAITING' — HLD:831 (task 11.12).
        //
        // Phục vụ nửa còn lại của vị từ claim trong WaitlistRepository.TryClaimNextAsync:
        // `status='Waiting' AND round_count < 3 ORDER BY registered_at ASC LIMIT 1
        // FOR UPDATE SKIP LOCKED`. Index FIFO ở trên chỉ có (campaign_id, registered_at),
        // nên `round_count < 3` phải lọc lại trên từng row đọc được — với entry đã hết vòng
        // nằm rải trong queue thì SKIP LOCKED phải đi qua chúng mỗi lần claim.
        //
        // Filter viết 'Waiting', KHÔNG phải 'WAITING' như HLD:831 ghi: Status dùng
        // HasConversion<string>() nên giá trị lưu trong cột là tên enum ("Waiting").
        // Dùng 'WAITING' sẽ tạo một index không bao giờ khớp row nào — Postgres nhận
        // câu lệnh, index tồn tại, và planner không bao giờ dùng nó. Cùng lý do và cùng
        // literal với index FIFO ngay trên.
        builder.HasIndex(w => new { w.CampaignId, w.RoundCount })
            .HasFilter("status = 'Waiting'");
    }
}