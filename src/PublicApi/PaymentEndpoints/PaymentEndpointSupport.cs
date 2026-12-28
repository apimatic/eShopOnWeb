using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointSupport
{
    public const string Jwt = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity: the only identity claim the token carries is the user name.</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } n ? n : throw new PaymentApiException(401, "The token carries no user name.");

    /// <summary>One boundary that turns domain and provider failures into distinct, leak-free responses.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentApiException ex)
        {
            return Results.Json(new ErrorBody(ex.Message, null, null, false), statusCode: ex.Status);
        }
        catch (PayPalException ex)
        {
            return Results.Json(new ErrorBody(ex.Message, ex.DebugId, ex.Issue, ex.OutcomeUnknown), statusCode: ex.HttpStatus);
        }
    }

    public record ErrorBody(string Message, string? PayPalDebugId, string? Issue, bool OutcomeUnknown);
}

public class BillingAddressDto
{
    public string? CountryCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea2 { get; set; }   // city
    public string? AdminArea1 { get; set; }   // state / province
    public string? PostalCode { get; set; }
}

/// <summary>Card details as sent by the shopper. Used once to call PayPal; never persisted or logged.</summary>
public class CardDto
{
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CardDto { redacted }";

    public CardInput ToInput()
    {
        var digits = new string((Number ?? "").Where(char.IsDigit).ToArray());
        if ((Number ?? "").Any(c => !(char.IsDigit(c) || c is ' ' or '-')) || digits.Length is < 12 or > 19 || !Luhn(digits))
            throw new PaymentApiException(400, "card.number is not a valid card number.");
        var expiry = NormalizeExpiry(Expiry);
        if (!string.IsNullOrEmpty(SecurityCode) && (SecurityCode.Length is < 3 or > 4 || SecurityCode.Any(c => !char.IsDigit(c))))
            throw new PaymentApiException(400, "card.securityCode must be 3 or 4 digits.");
        BillingAddressInput? billing = null;
        if (BillingAddress is { } b)
        {
            if (string.IsNullOrWhiteSpace(b.CountryCode) || b.CountryCode.Trim().Length != 2)
                throw new PaymentApiException(400, "card.billingAddress.countryCode must be a 2-letter ISO country code.");
            billing = new BillingAddressInput(b.CountryCode.Trim().ToUpperInvariant(), b.AddressLine1, b.AddressLine2, b.AdminArea2, b.AdminArea1, b.PostalCode);
        }
        return new CardInput(digits, expiry, SecurityCode, Name, billing);
    }

    private static string NormalizeExpiry(string? e)
    {
        e = e?.Trim() ?? "";
        int year, month;
        string[] p;
        if (e.Contains('-') && (p = e.Split('-')).Length == 2 && p[0].Length == 4 && int.TryParse(p[0], out year) && int.TryParse(p[1], out month)) { }
        else if (e.Contains('/') && (p = e.Split('/')).Length == 2 && int.TryParse(p[0], out month) && int.TryParse(p[1], out year))
        {
            if (p[1].Length == 2) year += 2000; else if (p[1].Length != 4) year = 0;
        }
        else throw new PaymentApiException(400, "card.expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        if (month is < 1 or > 12 || year < 2000) throw new PaymentApiException(400, "card.expiry is not a valid month/year.");
        var now = DateTime.UtcNow;
        if (year < now.Year || (year == now.Year && month < now.Month)) throw new PaymentApiException(400, "card.expiry is in the past.");
        return $"{year:D4}-{month:D2}";
    }

    private static bool Luhn(string digits)
    {
        var sum = 0; var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d; alt = !alt;
        }
        return sum % 10 == 0;
    }
}
