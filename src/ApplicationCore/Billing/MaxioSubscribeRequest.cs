namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Parameters for an idempotent "subscribe" operation against Maxio.
/// </summary>
/// <param name="CustomerReference">
/// Stable external identifier for the eShopOnWeb user (the Identity user id). Maxio enforces
/// uniqueness of the customer reference, which is what makes customer creation idempotent.
/// </param>
/// <param name="Email">Customer email address.</param>
/// <param name="FirstName">Customer first name (Maxio requires it to be non-blank).</param>
/// <param name="LastName">Customer last name (Maxio requires it to be non-blank).</param>
/// <param name="PlanHandle">Handle of the plan (Maxio product) to subscribe to.</param>
public sealed record MaxioSubscribeRequest(
    string CustomerReference,
    string Email,
    string FirstName,
    string LastName,
    string PlanHandle);