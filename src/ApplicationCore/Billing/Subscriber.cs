using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are made.
/// </summary>
public record Subscriber
{
    /// <summary>
    /// Stable key linking the user to their billing customer. User names are case-insensitive in
    /// eShopOnWeb, so the key is normalized to give one customer however the name was typed at sign-in.
    /// </summary>
    public string Reference { get; }

    public string Email { get; }
    public string FirstName { get; }

    /// <summary>eShopOnWeb does not collect names, but billing customers must have one.</summary>
    public string LastName => "eShopOnWeb";

    public Subscriber(string userName, string? email = null)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        Reference = userName.Trim().ToLowerInvariant();
        Email = string.IsNullOrWhiteSpace(email) ? Reference : email.Trim();
        FirstName = Email.Split('@')[0];
    }
}
