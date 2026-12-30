using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper as the billing system needs to see them.
/// </summary>
/// <param name="Reference">
/// Stable, never-changing reference for the shopper. The billing system holds exactly one customer per
/// reference, so it must be derived from an immutable identity and never from mutable profile data.
/// </param>
/// <param name="Email">Contact e-mail used when a billing customer has to be created.</param>
/// <param name="FirstName">Given name used when a billing customer has to be created.</param>
/// <param name="LastName">Family name used when a billing customer has to be created.</param>
public sealed record BillingCustomer
{
    public BillingCustomer(string reference, string email, string firstName, string lastName)
    {
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));
        FirstName = Guard.Against.NullOrWhiteSpace(firstName, nameof(firstName));
        LastName = Guard.Against.NullOrWhiteSpace(lastName, nameof(lastName));
    }

    public string Reference { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }
}
