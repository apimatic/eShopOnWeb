namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

/// <summary>
/// The eShopOnWeb identity behind a Maxio customer. <see cref="Reference"/> is the
/// stable key written to Maxio's customer.reference field; it must never depend on
/// database-generated ids because Maxio is the system of record across app restarts.
/// </summary>
public sealed record SubscriptionOwner(
    string Reference,
    string Email,
    string FirstName,
    string LastName);
