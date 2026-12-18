namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);
    public bool HasSubdomain => !string.IsNullOrWhiteSpace(Subdomain);
    public bool HasProductFamily => !string.IsNullOrWhiteSpace(ProductFamilyHandle);
    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}
