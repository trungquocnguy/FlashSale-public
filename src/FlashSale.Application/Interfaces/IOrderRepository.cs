using FlashSale.Domain.Entities;

namespace FlashSale.Application.Interfaces;

public interface IOrderRepository
{
    Task<Order> CreateAsync(Order order);
    Task<bool> ExistsAsync(Guid userId, Guid campaignId);
    Task<Order?> GetByIdAsync(Guid orderId);

    // Phase 2 — tracking required for state transitions
    Task<Order?> GetByIdForUpdateAsync(Guid orderId);

    /// <summary>
    /// Apply transition + persist. `orderWithTransition` là output của Order.TransitionTo().
    /// Implementation: attach order (modified), add transition, SaveChangesAsync in single tx.
    /// </summary>
    Task ApplyTransitionAsync(Order order, OrderTransition transition);

    /// <summary>
    /// Update đơn giản (không kèm transition). Dùng khi chỉ update metadata như
    /// Extended flag, PaymentAttemptCount.
    /// </summary>
    Task UpdateAsync(Order order);
}
