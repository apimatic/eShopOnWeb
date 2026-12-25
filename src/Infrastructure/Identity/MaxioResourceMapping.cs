using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Associates an eShop identity with a Maxio customer or subscription on a particular API site.
/// </summary>
public sealed class MaxioResourceMapping
{
    public string Key { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string ResourceType { get; set; } = string.Empty;
    public string? ProductHandle { get; set; }
    public string Reference { get; set; } = string.Empty;
    public int MaxioId { get; set; }
    public string ApiBaseUrl { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
