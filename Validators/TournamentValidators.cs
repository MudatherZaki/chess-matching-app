using FluentValidation;
using ChessApp.Backend.DTOs;

namespace ChessApp.Backend.Validators;

public class SetTournamentVenueRequestValidator : AbstractValidator<SetTournamentVenueRequest>
{
    public SetTournamentVenueRequestValidator()
    {
        RuleFor(x => x.VenueName).MaximumLength(200);
        RuleFor(x => x.Address).MaximumLength(500);
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180);
    }
}

public class SaveTournamentRequestValidator : AbstractValidator<SaveTournamentRequest>
{
    public SaveTournamentRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(300);
        RuleFor(x => x.VenueName).MaximumLength(200);
        RuleFor(x => x.Address).MaximumLength(500);
        RuleFor(x => x.City).MaximumLength(200);
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180);
        RuleFor(x => x.StartsAt).NotEmpty();
        RuleFor(x => x.EndsAt)
            .GreaterThanOrEqualTo(x => x.StartsAt)
            .When(x => x.EndsAt != null)
            .WithMessage("The end must be after the start");
        RuleFor(x => x.TimeControl).MaximumLength(300);
        RuleFor(x => x.Description).MaximumLength(4000);
        RuleFor(x => x.Url)
            .MaximumLength(500)
            .Must(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http"))
            .When(x => !string.IsNullOrWhiteSpace(x.Url))
            .WithMessage("Link must be a web address");
        RuleFor(x => x.Contact).MaximumLength(200);
        RuleFor(x => x.FideEventId)
            .Matches(@"^\d{1,12}$")
            .When(x => !string.IsNullOrWhiteSpace(x.FideEventId))
            .WithMessage("FIDE event code must be a number");
    }
}
