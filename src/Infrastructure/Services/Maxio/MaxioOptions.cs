using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Bound exclusively from the <c>Maxio:</c> configuration section.
/// Credentials come from user-secrets or Maxio__* environment variables; no value
/// is stored in appsettings or source control.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim API base address override.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API root. With no override, the server template from the
    /// authoritative spec (https://{site}.chargify.com) is used.
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        var baseAddress = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com"
            : BaseUrl!;

        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Maxio base address must be an absolute http(s) URL.");
        }

        // Relative request paths are appended to the base address, so ensure a trailing slash.
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    }
}
