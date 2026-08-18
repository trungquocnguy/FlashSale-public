using FlashSale.Domain.Enums;
using FlashSale.Domain.Exceptions;

namespace FlashSale.Domain.Entities;

/// <summary>
/// Waitlist entry. User opt-in khi bị reject (sold out / queue full).
/// Khi stock released → dequeue FIFO, cap 3 rounds per user.
/// </summary>
public class Waitlist
{
    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid CampaignId { get; private set; }
    public DateTimeOffset RegisteredAt { get; private set; }
    public DateTimeOffset? NotifiedAt { get; private set; }
    public int RoundCount { get; private set; }
    public WaitlistStatus Status { get; private set; }

    private Waitlist() { }

    public const int MaxRounds = 3;

    public static Waitlist Create(Guid userId, Guid campaignId)
    {
        if (userId == Guid.Empty)
        {
            throw new DomainException("UserId cannot be empty");
        }

        if (campaignId == Guid.Empty)
        {
            throw new DomainException("CampaignId cannot be empty");
        }

        return new Waitlist
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CampaignId = campaignId,
            RegisteredAt = DateTimeOffset.UtcNow,
            RoundCount = 0,
            Status = WaitlistStatus.Waiting
        };
    }

    public bool CanBeNotified() => Status == WaitlistStatus.Waiting && RoundCount < MaxRounds;

    public void MarkNotified()
    {
        if (!CanBeNotified())
        {
            throw new DomainException(
                $"Waitlist entry {Id} cannot be notified — status={Status}, rounds={RoundCount}/{MaxRounds}");
        }

        RoundCount += 1;
        NotifiedAt = DateTimeOffset.UtcNow;
        Status = RoundCount >= MaxRounds ? WaitlistStatus.Expired : WaitlistStatus.Notified;
    }

    /// <summary>
    /// User không pay → reset để thử lại (round_count đã tăng ở MarkNotified).
    /// Chuyển về Waiting để dequeue lần sau.
    /// </summary>
    public void ResetToWaiting()
    {
        if (Status != WaitlistStatus.Notified)
        {
            throw new DomainException("Can only reset Notified entries to Waiting");
        }

        if (RoundCount >= MaxRounds)
        {
            Status = WaitlistStatus.Expired;
        }
        else
        {
            Status = WaitlistStatus.Waiting;
        }
    }
}