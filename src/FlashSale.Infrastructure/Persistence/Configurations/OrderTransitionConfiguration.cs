using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FlashSale.Infrastructure.Persistence.Configurations;

public class OrderTransitionConfiguration : IEntityTypeConfiguration<OrderTransition>
{

    public void Configure(EntityTypeBuilder<OrderTransition> builder)
    {
        builder.ToTable("order_transitions");

        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).HasColumnName("id");

        builder.Property(t => t.OrderId).HasColumnName("order_id");

        // FromStatus nullable — entry đầu tiên không có from
        builder.Property(t => t.FromStatus)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("from_status")
            .IsRequired(false);

        builder.Property(t => t.ToStatus)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasColumnName("to_status")
            .IsRequired();

        builder.Property(t => t.TriggeredBy)
            .IsRequired()
            .HasMaxLength(50)
            .HasColumnName("triggered_by");

        builder.Property(t => t.Reason)
            .HasMaxLength(500)
            .HasColumnName("reason")
            .IsRequired(false);

        builder.Property(t => t.CreatedAt)
            .HasColumnName("created_at")
            .HasDefaultValueSql("NOW()");

        // FK: order_transitions → orders
        builder.HasOne<Order>()
            .WithMany()
            .HasForeignKey(t => t.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        // (order_id, created_at) — HLD:829 (task 11.12). Trước task này bảng này không có
        // index nào ngoài PK: mọi truy vấn lịch sử transition của một order (audit trail,
        // support) phải quét toàn bảng rồi sort. Composite thay cho chỉ order_id riêng vì
        // câu đọc điển hình là "lịch sử của order này, theo thứ tự thời gian".
        builder.HasIndex(t => new { t.OrderId, t.CreatedAt });
    }
}
