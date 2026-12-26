using FluentValidation;
using ChessApp.Backend.DTOs;

namespace ChessApp.Backend.Validators;

public class RegisterDeviceRequestValidator : AbstractValidator<RegisterDeviceRequest>
{
    public RegisterDeviceRequestValidator()
    {
        // FCM tokens are short and URL-safe
        RuleFor(x => x.Token).NotEmpty().MaximumLength(1024).Matches("^[A-Za-z0-9_:\\-]+$")
            .WithMessage("That isn't a push token");
        RuleFor(x => x.Platform).NotEmpty().Must(p => p is "android" or "ios")
            .WithMessage("Platform must be android or ios");
        RuleFor(x => x.Language).MaximumLength(10);
    }
}
