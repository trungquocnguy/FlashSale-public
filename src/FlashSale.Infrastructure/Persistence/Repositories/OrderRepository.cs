using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FlashSale.Infrastructure.Persistence.Repositories;

public class OrderRepository(FlashSaleDbContext context) : IOrderRepository
{
    public async Task<Order> CreateAsync(Order order)
    {
        var transition = OrderTransition.Create(
        orderId: order.Id,
        fromStatus: null,           // null = entry đầu tiên (không có trạng thái trước)
        toStatus: order.Status,
        triggeredBy: "system",
        reason: "Order created via flash sale queue");

        context.Orders.Add(order);
        context.OrderTransitions.Add(transition);

        await context.SaveChangesAsync();

        return order;
    }

    public async Task<bool> ExistsAsync(Guid userId, Guid campaignId)
    {
        return await context.Orders
            .AnyAsync(o => o.UserId == userId && o.CampaignId == campaignId);
    }

    public async Task<Order?> GetByIdAsync(Guid orderId)
    {
        return await context.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId);
    }

    public Task ApplyTransitionAsync(Order order, OrderTransition transition)
    {
        // order đã được mutate bởi caller (Order.TransitionTo)
        // Nếu order chưa tracked, attach + mark modified
        var entry = context.Entry(order);
        if (entry.State == EntityState.Detached)
        {
            context.Orders.Attach(order);
            entry.State = EntityState.Modified;
        }
        
        context.OrderTransitions.Add(transition);
        return context.SaveChangesAsync();
    }

    public async Task<Order?> GetByIdForUpdateAsync(Guid orderId)
    {
        return await context.Orders
            .FirstOrDefaultAsync(o => o.Id == orderId);
    }

    public async Task UpdateAsync(Order order)
    {
        var entry = context.Entry(order);
        if (entry.State == EntityState.Detached)
        {
            context.Orders.Attach(order);
            entry.State = EntityState.Modified;
        }
        await context.SaveChangesAsync();
    }
}
