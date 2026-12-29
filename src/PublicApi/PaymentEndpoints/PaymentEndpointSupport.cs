using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    /// <summary>The caller's identity always comes from the JWT (the token's name claim is the buyer id).</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new PaymentException(401, "The token carries no user name.");
}

public record BillingAddressBody(string? CountryCode, string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode);

/// <summary>Card details as sent by the shopper. Never persisted, never logged; <c>ToString</c> is masked on purpose.</summary>
public record CardBody(string? Number, string? Expiry, string? SecurityCode, string? Name, BillingAddressBody? BillingAddress)
{
    public CardInput ToInput() => new(
        Number ?? "", Expiry ?? "", SecurityCode, Name,
        BillingAddress is null ? null : new BillingAddressInput(BillingAddress.CountryCode, BillingAddress.AddressLine1, BillingAddress.AddressLine2, BillingAddress.City, BillingAddress.State, BillingAddress.PostalCode));

    public override string ToString() => "CardBody { ***masked*** }";
}
