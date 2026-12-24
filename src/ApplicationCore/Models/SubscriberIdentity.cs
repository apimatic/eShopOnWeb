using System;

namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>
/// The authenticated eShopOnWeb user, resolved from the caller's token.
/// </summary>
public sealed record SubscriberIdentity(
    string UserId,
    string Email,
    string FirstName,
    string LastName)
{
    /// <summary>
    /// Stable, unique customer reference sent to the billing system.
    /// </summary>
    public string CustomerReference => BuildCustomerReference(UserId);

    public static string BuildCustomerReference(string userId) => $"eshop-user-{userId}";

    public static SubscriberIdentity Create(string userId, string? email, string? userName)
    {
        var effectiveEmail = string.IsNullOrWhiteSpace(email) ? userName ?? "customer" : email;
        var localPart = effectiveEmail.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);

        var firstName = parts.Length > 0 ? parts[0] : "Customer";
        var lastName = parts.Length > 1 ? parts[^1] : "Customer";

        return new SubscriberIdentity(
            userId,
            effectiveEmail,
            Normalize(firstName),
            Normalize(lastName));
    }

    private static string Normalize(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return "Customer";
        return trimmed.Length > 80 ? trimmed[..80] : trimmed;
    }
}