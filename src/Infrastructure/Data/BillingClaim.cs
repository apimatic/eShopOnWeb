using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A committed primary key is permission to dispatch once. A null ProviderId is
// intentionally durable: a crash cannot tell us whether dispatch reached Maxio.
public sealed class BillingClaim
{
    public int SiteId { get; init; }
    public string Reference { get; init; } = "";
    public string CustomerReference { get; init; } = "";
    public string? PlanHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(c => new { c.SiteId, c.Reference });
        builder.Property(c => c.Reference).HasMaxLength(80).IsUnicode(false);
        builder.Property(c => c.CustomerReference).HasMaxLength(80).IsUnicode(false).IsRequired();
        builder.Property(c => c.PlanHandle).HasMaxLength(255);
        builder.HasIndex(c => new { c.SiteId, c.CustomerReference, c.ProviderId });
    }
}
