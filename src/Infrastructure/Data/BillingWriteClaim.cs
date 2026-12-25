using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A committed row with no provider ID means the write may have been sent. Never replay it.
public sealed class BillingWriteClaim
{
    public string Key { get; init; } = null!;
    public string Site { get; init; } = null!;
    public string CustomerReference { get; init; } = null!;
    public string Reference { get; init; } = null!;
    public string? PlanHandle { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset NextCheckAt { get; set; }
}

internal sealed class BillingWriteClaimConfiguration : IEntityTypeConfiguration<BillingWriteClaim>
{
    public void Configure(EntityTypeBuilder<BillingWriteClaim> builder)
    {
        builder.HasKey(x => x.Key);
        builder.Property(x => x.Key).HasMaxLength(64).IsUnicode(false);
        builder.Property(x => x.Site).HasMaxLength(63).IsUnicode(false);
        builder.Property(x => x.Reference).HasMaxLength(128).IsUnicode(false);
        builder.Property(x => x.CustomerReference).HasMaxLength(128).IsUnicode(false);
        builder.Property(x => x.PlanHandle).HasMaxLength(255);
        builder.Property(x => x.NextCheckAt).IsConcurrencyToken();
        builder.HasIndex(x => new { x.Site, x.ProviderId, x.NextCheckAt });
        builder.HasIndex(x => new { x.Site, x.CustomerReference });
    }
}
