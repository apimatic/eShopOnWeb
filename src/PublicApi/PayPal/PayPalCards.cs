using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalCards
{
    public static PayPalServerSdk.Models.Address Billing(BillingAddressInput? b) => new()
    {
        AddressLine1 = b?.AddressLine1 ?? "1 Main St",
        AddressLine2 = b?.AddressLine2,
        AdminArea2 = b?.City ?? "San Jose",
        AdminArea1 = b?.State ?? "CA",
        PostalCode = b?.PostalCode ?? "95131",
        CountryCode = string.IsNullOrWhiteSpace(b?.CountryCode) ? "US" : b!.CountryCode!.Trim().ToUpperInvariant()
    };
}
