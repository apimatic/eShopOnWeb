using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalOptions
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
        {
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it in user-secrets, environment variables, or the secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it in user-secrets, environment variables, or the secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured. Set PayPal:Environment to 'sandbox' before starting the app.");
        }

        if (!string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' for this build; the bundled SDK declares no live environment.");
        }

        if (string.IsNullOrWhiteSpace(Currency))
        {
            throw new InvalidOperationException("PayPal:Currency is not configured. Set PayPal:Currency to a three-letter ISO currency code before starting the app.");
        }

        var currency = Currency.Trim();
        if (currency.Length != 3 || !char.IsLetter(currency[0]) || !char.IsLetter(currency[1]) || !char.IsLetter(currency[2]))
        {
            throw new InvalidOperationException("PayPal:Currency must be a three-letter ISO currency code.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http or https URL when configured.");
            }
        }
    }

    public string CurrencyCode => Currency.Trim().ToUpperInvariant();
}
