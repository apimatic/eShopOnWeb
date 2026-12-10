namespace Microsoft.eShopWeb.ApplicationCore.Configuration;

/// <summary>
/// Strongly typed view of the <c>PayPal:</c> configuration section. Values are supplied by
/// the deployment (environment variables / user-secrets) and are never hard-coded.
/// </summary>
public class PayPalSettings
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
    public string? ReturnUrl { get; set; }
    public string? CancelUrl { get; set; }
}
