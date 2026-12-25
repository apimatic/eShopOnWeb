using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class BillingClaim
{
    public string Id { get; set; } = null!;
    public Guid AttemptId { get; private set; } = Guid.NewGuid();
    public string UserId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string? ProductHandle { get; set; }
    public string? CollectionMethod { get; set; }
    public int? CustomerId { get; set; }
    public int? ProviderId { get; set; }
    public string State { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastReconciledAt { get; set; }
}
