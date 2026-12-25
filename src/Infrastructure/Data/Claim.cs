using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A claim is inserted and saved before making the corresponding provider request.
public class Claim
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string? ProductHandle { get; set; }
    public int? CustomerId { get; set; }
    public int? ProviderId { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
