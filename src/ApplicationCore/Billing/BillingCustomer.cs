namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The billing-system identity of an app user.
/// </summary>
/// <remarks>
/// <see cref="Reference"/> is the durable link between an app user and their billing-system
/// customer. It is derived deterministically from the app user's identity, so re-running the
/// enrolment for the same user always resolves to the same billing-system customer instead of
/// creating a second one.
/// </remarks>
public class BillingCustomer
{
    /// <summary>Durable, unique reference used to look the customer up in the billing system.</summary>
    public string Reference { get; init; } = string.Empty;

    public string Email { get; init; } = string.Empty;

    public string FirstName { get; init; } = string.Empty;

    public string LastName { get; init; } = string.Empty;
}