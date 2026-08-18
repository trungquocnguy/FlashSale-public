using FlashSale.Domain.Entities;

namespace FlashSale.Application.Interfaces;

public interface IRegistrationRepository
{
    Task AddAsync(Registration registration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Kiểm tra user đã đăng ký campaign chưa — phục vụ idempotency của POST /register.
    /// </summary>
    Task<bool> ExistsAsync(Guid userId, Guid campaignId, CancellationToken cancellationToken = default);
}
