using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;

namespace FlashSale.Application.Interfaces;

public interface ICampaignRepository
{
    Task<Campaign?> GetByIdAsync(Guid campaignId);

    /// <summary>
    /// Lấy các campaign đang ACTIVE để thu thập metrics (task 12.4).
    /// </summary>
    Task<List<Campaign>> GetActiveCampaignsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Đổi status KHÔNG ghi audit. Không đủ cho PRD P1-11 —
    /// dùng <see cref="ApplyTransitionAsync"/> cho mọi transition có chủ đích.
    /// </summary>
    Task UpdateStatusAsync(Guid campaignId, CampaignStatus newStatus);

    /// <summary>
    /// Đổi status + ghi một row <c>campaign_transitions</c> trong CÙNG transaction
    /// (PRD P1-11: mỗi transition phải có audit ai/khi nào/vì sao).
    /// <paramref name="transition"/>.<c>ToStatus</c> là status mới; caller build nó từ
    /// <c>CampaignTransition.Create(...)</c> nên tự quyết định <c>triggeredBy</c>/<c>reason</c>.
    /// Hai thao tác phải cùng commit hoặc cùng rollback — status đổi mà thiếu audit row
    /// làm requirement "every transition is audited" thành sai âm thầm.
    /// </summary>
    Task ApplyTransitionAsync(
        Guid campaignId,
        CampaignTransition transition,
        CancellationToken cancellationToken = default);
}
