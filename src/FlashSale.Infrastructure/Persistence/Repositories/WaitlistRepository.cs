using FlashSale.Application.Interfaces;
using FlashSale.Domain.Entities;
using FlashSale.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FlashSale.Infrastructure.Persistence.Repositories;

/// <summary>
/// Waitlist persistence. Xem <see cref="IWaitlistRepository"/>.
///
/// <para>
/// <b>Điểm quan trọng nhất của class này: <see cref="TryClaimNextAsync"/> mở một transaction
/// và GIỮ nó cho tới khi <see cref="UpdateAsync"/> commit.</b> Không có transaction thì
/// <c>FOR UPDATE SKIP LOCKED</c> chỉ là trang trí: ở autocommit, Postgres nhả row lock ngay
/// khi câu SELECT kết thúc, nên hai worker chạy lệch nhau vài ms đều claim đúng một entry và
/// user bị offer hai lần. Lock phải sống qua được nhịp <c>MarkNotified()</c> + UPDATE.
/// </para>
/// </summary>
public class WaitlistRepository(FlashSaleDbContext context) : IWaitlistRepository
{
    /// <summary>
    /// Transaction do CHÍNH repository này mở trong <see cref="TryClaimNextAsync"/>.
    /// Null khi transaction là của người khác (hoặc không có) — lúc đó
    /// <see cref="UpdateAsync"/> chỉ SaveChanges, không commit hộ ai.
    /// </summary>
    private IDbContextTransaction? _claimTransaction;

    public async Task AddAsync(Waitlist entry, CancellationToken cancellationToken = default)
    {
        context.Waitlists.Add(entry);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<Waitlist?> TryClaimNextAsync(
        Guid campaignId, CancellationToken cancellationToken = default)
    {
        // Chỉ tự mở transaction khi chưa có sẵn. Mở lồng nhau sẽ throw, và nếu caller
        // đã có transaction riêng thì lock của họ đã đủ rộng — không cần và không được
        // commit hộ họ.
        bool ownsTransaction = context.Database.CurrentTransaction is null;
        if (ownsTransaction)
        {
            _claimTransaction = await context.Database.BeginTransactionAsync(cancellationToken);
        }

        try
        {
            // Status lưu dạng string qua HasConversion<string>() → so sánh với tên enum
            // ("Waiting"), đúng như filter của index IX_waitlist_campaign_id_registered_at.
            // MaxRounds lấy từ domain, KHÔNG hardcode 3 trong SQL: cap là luật của
            // Waitlist.MarkNotified, hai nơi ghi số 3 sẽ trôi khỏi nhau.
            string waiting = nameof(WaitlistStatus.Waiting);

            // ToListAsync (không FirstOrDefaultAsync): mọi LINQ operator nối sau
            // FromSqlInterpolated đều khiến EF bọc câu lệnh thành
            // "SELECT * FROM (<sql>) t LIMIT 1", và locking clause nằm trong subquery là
            // vùng xám của Postgres. SQL đã có LIMIT 1 nên list tối đa một phần tử.
            //
            // KHÔNG AsNoTracking: entity trả về phải được track để MarkNotified() ở tầng
            // service được SaveChanges nhìn thấy.
            var rows = await context.Waitlists
                .FromSqlInterpolated($"""
                    SELECT * FROM waitlist
                    WHERE campaign_id = {campaignId}
                      AND status = {waiting}
                      AND round_count < {Waitlist.MaxRounds}
                    ORDER BY registered_at ASC
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                    """)
                .ToListAsync(cancellationToken);

            var next = rows.FirstOrDefault();

            if (next is null && _claimTransaction is not null)
            {
                // Không claim được gì → nhả transaction NGAY. Giữ nó lại sẽ làm
                // ICampaignRepository.ApplyTransitionAsync (task 2.6, tự BeginTransaction)
                // throw ở đúng đường ENDED mà task 6.3 cần đi.
                await _claimTransaction.RollbackAsync(cancellationToken);
                await _claimTransaction.DisposeAsync();
                _claimTransaction = null;
            }

            return next;
        }
        catch
        {
            if (_claimTransaction is not null)
            {
                await _claimTransaction.DisposeAsync();
                _claimTransaction = null;
            }
            throw;
        }
    }

    public async Task UpdateAsync(Waitlist entry, CancellationToken cancellationToken = default)
    {
        var entry_ = context.Entry(entry);
        if (entry_.State == EntityState.Detached)
        {
            context.Waitlists.Attach(entry);
            entry_.State = EntityState.Modified;
        }

        await context.SaveChangesAsync(cancellationToken);

        // Commit transaction của lần claim (nếu có) — tới đây row đã được đánh dấu, giữ
        // lock thêm không còn ý nghĩa. Nếu caller gọi UpdateAsync mà không qua
        // TryClaimNextAsync (ví dụ ResetToWaiting) thì không có gì để commit.
        if (_claimTransaction is not null)
        {
            await _claimTransaction.CommitAsync(cancellationToken);
            await _claimTransaction.DisposeAsync();
            _claimTransaction = null;
        }
    }

    public async Task<int> CountWaitingAsync(Guid campaignId, CancellationToken cancellationToken = default)
    {
        return await context.Waitlists
            .AsNoTracking()
            .CountAsync(
                w => w.CampaignId == campaignId && w.Status == WaitlistStatus.Waiting,
                cancellationToken);
    }

    public async Task<int> GetPositionAsync(
        Guid userId, Guid campaignId, CancellationToken cancellationToken = default)
    {
        var entry = await context.Waitlists
            .AsNoTracking()
            .FirstOrDefaultAsync(
                w => w.UserId == userId && w.CampaignId == campaignId, cancellationToken);

        // Không có entry, hoặc entry đã rời khỏi hàng chờ (Notified/Expired) → 0,
        // đúng contract của interface: 0 nghĩa là "không có entry WAITING".
        if (entry is null || entry.Status != WaitlistStatus.Waiting)
        {
            return 0;
        }

        // 1-based: đếm cả chính mình (RegisteredAt <=).
        return await context.Waitlists
            .AsNoTracking()
            .CountAsync(
                w => w.CampaignId == campaignId
                     && w.Status == WaitlistStatus.Waiting
                     && w.RegisteredAt <= entry.RegisteredAt,
                cancellationToken);
    }

    public async Task<bool> ExistsAsync(
        Guid userId, Guid campaignId, CancellationToken cancellationToken = default)
    {
        return await context.Waitlists
            .AsNoTracking()
            .AnyAsync(w => w.UserId == userId && w.CampaignId == campaignId, cancellationToken);
    }
}
