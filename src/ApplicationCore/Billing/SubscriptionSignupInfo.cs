namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The identity information the billing service needs about the authenticated eShopOnWeb user
/// in order to (idempotently) ensure a matching Maxio customer exists.
/// <para>
/// <paramref name="UserName"/> is the stable eShopOnWeb identity key: the Maxio customer
/// reference and subscription references are derived from it, so repeated sign-ups for the
/// same user resolve to the same Maxio records.
/// </para>
/// </summary>
public record SubscriptionSignupInfo(
    string UserName,
    string Email,
    string FirstName,
    string LastName);