using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerMapping
{
    public string SiteSubdomain { get; set; } = string.Empty;
    public string ApplicationUserId { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public string Status { get; set; } = MaxioProvisioningStatus.Provisioning;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
