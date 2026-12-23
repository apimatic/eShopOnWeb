using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable claim and mapping for the Maxio customer corresponding to one eShop identity.
/// </summary>
public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public string CustomerReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public string State { get; set; } = MaxioLinkState.Reserved;

    public Guid ConcurrencyToken { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class MaxioLinkState
{
    public const string Reserved = "Reserved";
    public const string Creating = "Creating";
    public const string Ready = "Ready";
}
