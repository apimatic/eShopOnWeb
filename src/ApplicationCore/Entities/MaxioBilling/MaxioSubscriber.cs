namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// The eShopOnWeb user identity used to ensure a Maxio customer exists and to
/// enroll (subscribe) that customer to a plan.
/// </summary>
public class MaxioSubscriber
{
    /// <summary>The eShopOnWeb user id (used as the stable Maxio customer reference anchor).</summary>
    public string UserId { get; init; } = string.Empty;

    public string Email { get; init; } = string.Empty;

    public string FirstName { get; init; } = string.Empty;

    public string LastName { get; init; } = string.Empty;

    /// <summary>
    /// Deterministic customer reference stored in Maxio so the same eShopOnWeb user
    /// always maps to the same Maxio customer (idempotent customer creation).
    /// </summary>
    public string CustomerReference => $"eshop-{UserId}";
}