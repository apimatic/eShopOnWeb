using System;
using Microsoft.eShopWeb.Maxio.Models;

namespace Microsoft.eShopWeb.Maxio;

/// <summary>
/// Identity of the logged-in eShopOnWeb shopper, derived from the JWT of the
/// current PublicApi request. Used to map an eShopOnWeb user onto a Maxio customer.
/// </summary>
public sealed record ShopperIdentity
{
    public ShopperIdentity(string userId, string userName, string email, string firstName, string lastName)
    {
        UserId = userId;
        UserName = userName;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    /// <summary>eShopOnWeb Identity user id.</summary>
    public string UserId { get; }

    /// <summary>eShopOnWeb user name (the login / e-mail address).</summary>
    public string UserName { get; }

    public string Email { get; }

    public string FirstName { get; }

    public string LastName { get; }

    /// <summary>
    /// Deterministic Maxio customer reference for this shopper. Maxio enforces
    /// uniqueness of the customer reference, which is what makes customer creation
    /// idempotent across retries and double-clicks.
    /// </summary>
    public string CustomerReference => $"eshop-user-{UserId}";
}

/// <summary>
/// A subscribable plan offered by the configured Maxio product family.
/// Plans are Maxio products (spec: Product.yaml) that belong to the family
/// identified by Maxio:ProductFamilyHandle.
/// </summary>
public sealed class SubscriptionPlan
{
    public required string Handle { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public long PriceInCents { get; init; }

    public decimal Price => PriceInCents / 100m;

    public int Interval { get; init; }

    /// <summary>"month" or "day" (spec: Interval-Unit.yaml).</summary>
    public string? IntervalUnit { get; init; }

    public string? ProductFamilyHandle { get; init; }

    public string? ProductFamilyName { get; init; }

    /// <summary>Whether Maxio requires a payment profile for this plan (spec: Product.yaml, require_credit_card).</summary>
    public bool RequireCreditCard { get; init; }

    public static SubscriptionPlan FromProduct(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? throw new InvalidOperationException($"Product {product.Id} has no handle and cannot be subscribed to by handle."),
        Name = product.Name ?? product.Handle ?? $"Product {product.Id}",
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        ProductFamilyHandle = product.ProductFamily?.Handle,
        ProductFamilyName = product.ProductFamily?.Name,
        RequireCreditCard = product.RequireCreditCard,
    };
}

/// <summary>
/// Outcome of a subscribe operation: the Maxio subscription plus whether it already
/// existed (idempotent re-subscribe) or was just created.
/// </summary>
public sealed record SubscribeResult(MaxioSubscription Subscription, bool AlreadyExisted);