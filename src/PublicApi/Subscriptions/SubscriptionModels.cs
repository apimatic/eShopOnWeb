using System;
using System.Linq;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A plan (Maxio product) that a shopper can subscribe to.</summary>
public sealed class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequiresPaymentProfile { get; set; }
}

/// <summary>Subscription details returned by the API, sourced from Maxio.</summary>
public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string? Reference { get; set; }
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; set; }
    public int? BillingInterval { get; set; }
    public string? BillingIntervalUnit { get; set; }
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>The next regularly scheduled billing date reported by Maxio.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
}

/// <summary>Result of a subscribe request; <see cref="Created"/> is false on an idempotent replay.</summary>
public sealed record SubscriptionResult(SubscriptionDto Subscription, bool Created);

/// <summary>The minimal customer information required by Maxio's Create Customer operation.</summary>
public sealed record CustomerIdentity(string Reference, string Email, string FirstName, string LastName)
{
    public static CustomerIdentity FromPrincipal(ClaimsPrincipal principal)
    {
        // The PublicApi JWT currently carries the user name (e-mail) as ClaimTypes.Name.
        // Standard identity claims are honoured when a token provides them.
        var name = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.Identity?.Name;

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("The authenticated token does not contain a user identity.");
        }

        name = name.Trim();
        var email = principal.FindFirstValue(ClaimTypes.Email)
            ?? (name.Contains('@') ? name : $"{name}@localhost");
        var firstName = principal.FindFirstValue(ClaimTypes.GivenName)
            ?? DeriveFirstName(name);
        var lastName = principal.FindFirstValue(ClaimTypes.Surname) ?? "Customer";

        // Stable across requests and re-seeds: Maxio references are app-owned identifiers.
        return new CustomerIdentity($"eshop-web:{name.ToLowerInvariant()}", email, firstName, lastName);
    }

    private static string DeriveFirstName(string name)
    {
        var localPart = name.Split('@')[0];
        var words = localPart.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0
            ? "eShopOnWeb"
            : string.Join(" ", words.Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
    }
}
