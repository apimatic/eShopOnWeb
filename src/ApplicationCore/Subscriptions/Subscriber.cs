using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations run.
/// </summary>
public record Subscriber
{
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        Reference = userName.Trim().ToLowerInvariant();
        Email = email.Trim();

        // The identity store holds no personal names, but the billing system requires them.
        var localPart = Email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_' }, 2, StringSplitOptions.RemoveEmptyEntries);
        FirstName = parts.Length > 0 ? parts[0] : Reference;
        LastName = parts.Length > 1 ? parts[1] : "Shopper";
    }

    /// <summary>
    /// Stable key linking the user to their billing customer. It is derived from the user name
    /// rather than the identity id, which is regenerated whenever an in-memory store restarts.
    /// </summary>
    public string Reference { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }
}
