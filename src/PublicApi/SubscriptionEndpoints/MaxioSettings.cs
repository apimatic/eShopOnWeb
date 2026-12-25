using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public const string Section = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(Subdomain)
        || !string.IsNullOrWhiteSpace(ProductFamilyHandle) || !string.IsNullOrWhiteSpace(BaseUrl);

    public Uri? GetBaseAddress(bool development)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle)) return null;

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Length > 63 ||
                Subdomain.StartsWith('-') || Subdomain.EndsWith('-')) return null;
            foreach (var c in Subdomain)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-') return null;
            }
            return new Uri($"https://{Subdomain}.chargify.com/");
        }

        return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (development && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }
}

internal sealed class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public static BillingException Unavailable() => new(StatusCodes.Status503ServiceUnavailable,
        "Subscription billing is unavailable. Try again later.");

    public static BillingException InvalidResponse() => new(StatusCodes.Status502BadGateway,
        "The billing service did not return a usable response.");
}
