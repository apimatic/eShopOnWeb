using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    public string SiteScope => HasValidSubdomain() ? Subdomain!.ToLowerInvariant() : BaseUrl!;

    public bool HasValidSubdomain() =>
        !string.IsNullOrWhiteSpace(Subdomain)
        && Subdomain.Length <= 63
        && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns
        && !Subdomain.Contains('.');

    public bool HasValidBaseUrl() =>
        string.IsNullOrEmpty(BaseUrl)
        || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(address.UserInfo));
}
