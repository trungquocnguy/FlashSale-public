namespace FlashSale.Application.DTOs;

public record CampaignDto(
    Guid Id,
    string Name,
    string Status,
    decimal Price,
    int InitialStock,
    int MaxPerUser,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt);
