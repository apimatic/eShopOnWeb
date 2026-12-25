namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? MaxioCustomerId { get; set; }

    public System.DateTimeOffset UpdatedAtUtc { get; set; } = System.DateTimeOffset.UtcNow;
}
