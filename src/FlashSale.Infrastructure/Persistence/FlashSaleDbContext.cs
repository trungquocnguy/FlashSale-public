using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Infrastructure.Persistence;

public class FlashSaleDbContext : DbContext
{
    public FlashSaleDbContext(DbContextOptions<FlashSaleDbContext> options) : base(options) { }

    public DbSet<Campaign> Campaigns { get; set; }
    public DbSet<Order> Orders { get; set; }
    public DbSet<OrderTransition> OrderTransitions { get; set; }
    public DbSet<PaymentLog> PaymentLogs { get; set; }
    public DbSet<Waitlist> Waitlists { get; set; }
    public DbSet<CampaignTransition> CampaignTransitions { get; set; }
    public DbSet<Registration> Registrations { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(FlashSaleDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }
}
