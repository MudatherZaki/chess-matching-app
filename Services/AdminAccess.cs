using Microsoft.Extensions.Options;

namespace ChessApp.Backend.Services;

public class AdminOptions
{
    public const string Section = "Admin";

    // Email addresses of admin accounts, comma separated
    // (on Render: Admin__Emails=you@example.com,other@example.com)
    public string Emails { get; set; } = "";
}

public interface IAdminAccess
{
    bool IsAdmin(string email);
}

/// <summary>
/// Admins are the accounts whose emails are listed in Admin:Emails. Keeping
/// the list in server settings means nobody can make themselves an admin
/// from the app.
/// </summary>
public class AdminAccess : IAdminAccess
{
    private readonly HashSet<string> _emails;

    public AdminAccess(IOptions<AdminOptions> options)
    {
        _emails = options.Value.Emails
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.ToLowerInvariant())
            .ToHashSet();
    }

    public bool IsAdmin(string email) => _emails.Contains(email.Trim().ToLowerInvariant());
}
