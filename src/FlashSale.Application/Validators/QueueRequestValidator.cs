using FluentValidation;

namespace FlashSale.Application.Validators;

public class QueueRequestValidator : AbstractValidator<QueueRequest>
{
    public QueueRequestValidator()
    {
        RuleFor(x => x.CampaignId)
            .NotEmpty()
            .WithMessage("CampaignId is required");
    }
}

// Request DTO — nếu cần truyền thêm data qua body
public record QueueRequest(Guid CampaignId);
