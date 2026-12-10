using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentsEndpoints;

internal static class PaymentEndpointHelpers
{
    public static string? GetBuyerId(IHttpContextAccessor accessor) =>
        accessor.HttpContext?.User?.Identity?.Name;

    public static CardInput ToCardInput(CardRequest card) =>
        new(
            card.Name,
            card.Number,
            card.Expiry,
            card.SecurityCode,
            card.BillingAddress is null
                ? null
                : new AddressInput(
                    card.BillingAddress.AddressLine1,
                    card.BillingAddress.AddressLine2,
                    card.BillingAddress.AdminArea1,
                    card.BillingAddress.AdminArea2,
                    card.BillingAddress.PostalCode,
                    card.BillingAddress.CountryCode ?? "US"));

    public static ShippingAddressInput? ToShippingAddress(ShippingAddressRequest? address) =>
        address is null
            ? null
            : new ShippingAddressInput(address.Street, address.City, address.State, address.Country, address.ZipCode);
}
