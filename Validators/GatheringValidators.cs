using FluentValidation;
using ChessApp.Backend.DTOs;

namespace ChessApp.Backend.Validators;

public class CreateGatheringRequestValidator : AbstractValidator<CreateGatheringRequest>
{
    public CreateGatheringRequestValidator()
    {
        RuleFor(x => x.VenueName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Note).MaximumLength(500);
        RuleFor(x => x.BoardCount).InclusiveBetween(0, GatheringRules.MaxBoardsPerPerson);

        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180);

        RuleFor(x => x.EndsAt)
            .GreaterThan(x => x.StartsAt)
            .WithMessage("The gathering must end after it starts");
        RuleFor(x => x.EndsAt)
            .GreaterThan(_ => DateTime.UtcNow)
            .WithMessage("The gathering must end in the future");
        RuleFor(x => x)
            .Must(x => x.EndsAt - x.StartsAt <= TimeSpan.FromHours(12))
            .WithName("EndsAt")
            .WithMessage("A gathering can last at most 12 hours");
        RuleFor(x => x.StartsAt)
            .LessThan(_ => DateTime.UtcNow.AddDays(14))
            .WithMessage("A gathering can start at most 14 days from now");
    }
}

public class JoinGatheringRequestValidator : AbstractValidator<JoinGatheringRequest>
{
    public JoinGatheringRequestValidator()
    {
        RuleFor(x => x.Message).MaximumLength(500);
        RuleFor(x => x.BoardCount).InclusiveBetween(0, GatheringRules.MaxBoardsPerPerson);
    }
}

public class UpdateMyBoardsRequestValidator : AbstractValidator<UpdateMyBoardsRequest>
{
    public UpdateMyBoardsRequestValidator()
    {
        RuleFor(x => x.BoardCount).InclusiveBetween(0, GatheringRules.MaxBoardsPerPerson);
    }
}

public static class GatheringRules
{
    // Generous: a club organiser might bring a bag of sets, but not a hundred
    public const int MaxBoardsPerPerson = 20;
}

public class SendGatheringMessageRequestValidator : AbstractValidator<SendGatheringMessageRequest>
{
    public SendGatheringMessageRequestValidator()
    {
        RuleFor(x => x.Body)
            .NotEmpty().WithMessage("Write a message first")
            .Must(body => !string.IsNullOrWhiteSpace(body)).WithMessage("Write a message first")
            .MaximumLength(1000);
    }
}
