using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class BillingAddressRequest
{
    public string? Line1 { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? Line2 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

public static class PaymentEndpointHelpers
{
    public static string GetUsername(HttpContext context)
    {
        var name = context.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = context.User?.FindFirstValue(ClaimTypes.Name);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentException(401, "A signed-in shopper is required.", "missing_identity");
        }

        return name!;
    }

    public static CardDetailsInput? BuildCard(
        string? number,
        string? expiry,
        string? securityCode,
        string? name,
        string? brand,
        BillingAddressRequest? billingAddress)
    {
        var hasAny = !string.IsNullOrWhiteSpace(number)
            || !string.IsNullOrWhiteSpace(expiry)
            || !string.IsNullOrWhiteSpace(securityCode)
            || !string.IsNullOrWhiteSpace(name);
        if (!hasAny)
        {
            return null;
        }

        return new CardDetailsInput(
            name ?? string.Empty,
            number ?? string.Empty,
            expiry ?? string.Empty,
            securityCode ?? string.Empty,
            brand,
            MapBillingAddress(billingAddress));
    }

    public static CardBillingAddressInput? MapBillingAddress(BillingAddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }

        return new CardBillingAddressInput(
            address.Line1 ?? address.AddressLine1 ?? address.Street,
            address.Line2 ?? address.AddressLine2,
            address.City ?? address.AdminArea2,
            address.State ?? address.AdminArea1,
            address.PostalCode ?? address.ZipCode ?? address.Zip,
            address.CountryCode ?? address.Country);
    }
}
