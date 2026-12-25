using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingSettings
{
    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }

    public static MaxioBillingSettings BindAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioBillingSettings>() ?? new MaxioBillingSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.IsWellFormedUriString(settings.BaseUrl, UriKind.Absolute))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when configured.");

        return settings;
    }
}
