using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// Values are supplied by user-secrets or environment variables; none are stored in source control.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key used as the HTTP Basic user name (password is always "X").</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Billing API site subdomain, used to derive the US site base URL.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that contains the subscribe plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim base-address override. When set it is used instead of deriving
    /// <c>https://{subdomain}.chargify.com</c> (for example for EU hosting or a gateway).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Returns the HTTP base address. A configured override is used verbatim (only a
    /// trailing slash is added when absent, so relative paths compose correctly).
    /// </summary>
    public string GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.EndsWith("/", StringComparison.Ordinal) ? BaseUrl : BaseUrl + "/";
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException("Neither Maxio:BaseUrl nor Maxio:Subdomain is configured.");
        }

        // Billing API site URL (US environment), per the Billing API documentation.
        return $"https://{Subdomain}.chargify.com/";
    }
}

/// <summary>Fails startup when required Maxio settings are absent, without disclosing values.</summary>
public sealed class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        if (options is null)
        {
            return ValidateOptionsResult.Fail("Maxio configuration section is missing.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            return ValidateOptionsResult.Fail("Maxio:ApiKey must be configured.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            return ValidateOptionsResult.Fail("Maxio:Subdomain must be configured when Maxio:BaseUrl is not set.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            return ValidateOptionsResult.Fail("Maxio:ProductFamilyHandle must be configured.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri))
        {
            return ValidateOptionsResult.Fail("Maxio:BaseUrl must be an absolute URL when provided.");
        }

        return ValidateOptionsResult.Success;
    }
}
