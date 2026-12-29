using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record BillingAddressDto(string CountryCode, string? AddressLine1, string? City, string? State, string? PostalCode);

/// <summary>Card details exist only in the request and are forwarded to PayPal; they are never stored or logged.</summary>
public record CardDto(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressDto? BillingAddress)
{
    public CardDetails ToDetails() => new(Number, Expiry, SecurityCode, Name,
        BillingAddress is null ? null : new BillingAddressDetails(BillingAddress.CountryCode, BillingAddress.AddressLine1,
            BillingAddress.City, BillingAddress.State, BillingAddress.PostalCode));

    // Never let a card number reach a log through ToString().
    public override string ToString() => nameof(CardDto);
}

internal static class PaymentEndpointAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity is the token's name claim (the same value as Order.BuyerId).</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new PaymentException(PaymentFailureKind.BadRequest, "The token carries no user name.");
}
