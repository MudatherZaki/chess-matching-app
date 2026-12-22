using FluentValidation;
using ChessApp.Backend.DTOs;
using ChessApp.Backend.Services;

namespace ChessApp.Backend.Validators;

public class SetAvailabilityRequestValidator : AbstractValidator<SetAvailabilityRequest>
{
    public SetAvailabilityRequestValidator()
    {
        // Only require a real coordinate when the user is actually going
        // available - "go offline" requests send (0, 0) as a placeholder
        // (see mobile's locationStore.setUnavailable) and shouldn't be
        // rejected for it.
        RuleFor(x => x.Latitude)
            .InclusiveBetween(-90, 90)
            .When(x => x.IsAvailable);

        RuleFor(x => x.Longitude)
            .InclusiveBetween(-180, 180)
            .When(x => x.IsAvailable);

        RuleFor(x => x.ExpiresInHours)
            .InclusiveBetween(1, 24)
            .WithMessage("Availability must expire between 1 and 24 hours from now");

        RuleFor(x => x.ExpiresInMinutes)
            .InclusiveBetween(BeaconRules.MinMinutes, BeaconRules.MaxMinutes)
            .When(x => x.ExpiresInMinutes.HasValue)
            .WithMessage($"Your beacon can stay on for {BeaconRules.MinMinutes} minutes up to 24 hours");
    }
}

public class SendQuickMatchRequestValidator : AbstractValidator<SendQuickMatchRequest>
{
    public SendQuickMatchRequestValidator()
    {
        RuleFor(x => x.RecipientId).NotEmpty();
        RuleFor(x => x.BoardCount).InclusiveBetween(0, GatheringRules.MaxBoardsPerPerson);
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180);
    }
}

public class AcceptQuickMatchRequestValidator : AbstractValidator<AcceptQuickMatchRequest>
{
    public AcceptQuickMatchRequestValidator()
    {
        RuleFor(x => x.BoardCount).InclusiveBetween(0, GatheringRules.MaxBoardsPerPerson);
    }
}
