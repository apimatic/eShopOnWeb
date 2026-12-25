using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// This is a dispatch journal, not a local copy of a Maxio subscription.
public sealed class BillingClaim
{
    public string Reference { get; init; } = null!;
    public string SiteKey { get; init; } = null!;
    public string OwnerKey { get; init; } = null!;
    public string? PlanHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset NextCheckAt { get; set; }
}

internal sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.HasKey(x => x.Reference);
        builder.Property(x => x.Reference).HasMaxLength(80).IsUnicode(false);
        builder.Property(x => x.SiteKey).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.OwnerKey).HasMaxLength(80).IsUnicode(false).IsRequired();
        builder.Property(x => x.PlanHandle).HasMaxLength(255);
        builder.Property(x => x.ProviderId).IsConcurrencyToken();
        builder.HasIndex(x => new { x.SiteKey, x.ProviderId, x.NextCheckAt });
        builder.HasIndex(x => new { x.SiteKey, x.OwnerKey });
    }
}
