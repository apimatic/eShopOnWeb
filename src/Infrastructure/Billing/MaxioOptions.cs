using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public void EnsureApiConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new BillingException("Maxio billing is not configured: Maxio:ApiKey is missing.", 503);
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingException("Maxio billing is not configured: set Maxio:Subdomain or Maxio:BaseUrl.", 503);
        }
    }

    public string ResolveBaseUrl()
    {
        EnsureApiConfigured();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        return $"https://{Subdomain.Trim()}.chargify.com";
    }

    public string ResolveProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new BillingException("Maxio billing is not configured: Maxio:ProductFamilyHandle is missing.", 503);
        }

        return ProductFamilyHandle.Trim();
    }
}
