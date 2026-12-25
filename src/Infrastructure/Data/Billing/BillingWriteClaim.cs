using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Billing;

public sealed class BillingWriteClaim
{
    public Guid DispatchId { get; init; } = Guid.NewGuid();
    public string Reference { get; init; } = null!;
    public string Site { get; init; } = null!;
    public string CustomerReference { get; init; } = null!;
    public string? FamilyHandle { get; init; }
    public string? PlanHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastCheckedAt { get; set; }
}
