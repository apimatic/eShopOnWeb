using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string AdminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Tag = "PaymentEndpoints";

    /// <summary>The caller's identity always comes from the validated token, never from the request.</summary>
    public static string Caller(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new PaymentException(PaymentErrorKind.NotFound, "Caller identity could not be determined.");
        return name;
    }

    public static DateTimeOffset ParseDate(string? raw, string name)
    {
        var s = raw?.Trim() ?? "";
        // a literal '+' in a query string arrives as a space ("...T00:00:00 01:00")
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            && !DateTimeOffset.TryParse(s.Replace(' ', '+'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out d))
            throw new PaymentException(PaymentErrorKind.BadRequest, $"'{name}' must be an ISO-8601 date-time.");
        return d;
    }

    public static CardInput? ToCard(CardDto? c) => c is null ? null : new CardInput(c.Name ?? c.CardholderName,
        c.Number ?? c.CardNumber, c.Expiry ?? (c.ExpiryMonth is not null && c.ExpiryYear is not null ? $"{c.ExpiryYear}-{c.ExpiryMonth}".Replace(" ", "") : null),
        c.SecurityCode ?? c.Cvv ?? c.Cvc,
        c.BillingAddress is null ? null : new BillingAddressInput(c.BillingAddress.AddressLine1 ?? c.BillingAddress.Street, c.BillingAddress.AddressLine2,
            c.BillingAddress.AdminArea2 ?? c.BillingAddress.City, c.BillingAddress.AdminArea1 ?? c.BillingAddress.State,
            c.BillingAddress.PostalCode ?? c.BillingAddress.ZipCode, c.BillingAddress.CountryCode ?? c.BillingAddress.Country));
}

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
    // friendly aliases
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? ZipCode { get; set; }
    public string? Country { get; set; }
}

/// <summary>Card details as received; held in memory for one call only. Never logged, never persisted.</summary>
public class CardDto
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    /// <summary>YYYY-MM or MM/YY</summary>
    public string? Expiry { get; set; }
    public string? ExpiryMonth { get; set; }
    public string? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
}
