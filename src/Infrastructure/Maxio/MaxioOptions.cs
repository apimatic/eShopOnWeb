using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new SubscriptionBillingException("Maxio:ApiKey is not configured.", SubscriptionBillingFailure.Configuration);
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new SubscriptionBillingException("Maxio:ProductFamilyHandle is not configured.", SubscriptionBillingFailure.Configuration);
        }

        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new SubscriptionBillingException("Maxio:Subdomain or Maxio:BaseUrl must be configured.", SubscriptionBillingFailure.Configuration);
        }
    }

    public string ResolveBaseUrl()
    {
        Validate();

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.Trim().TrimEnd('/');
        }

        var subdomain = Subdomain!.Trim().TrimEnd('/');
        if (subdomain.Contains('.'))
        {
            return $"https://{subdomain}";
        }

        return $"https://{subdomain}.chargify.com";
    }
}
