using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// A null ProviderId reserves the write, including while its outcome is unknown.
// References are stable across API key rotations and contain no contact information.
internal sealed class BillingClaim
{
    public required string Site { get; init; }
    public required string Reference { get; init; }
    public required string CustomerReference { get; init; }
    public int? CustomerId { get; init; }
    public string? ProductHandle { get; init; }
    public Guid Attempt { get; init; } = Guid.NewGuid();
    public DateTime CreatedUtc { get; set; }
    public DateTime CheckAfterUtc { get; set; }
    public int? ProviderId { get; set; }

    public static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal sealed class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");
        builder.HasKey(c => new { c.Site, c.Reference });
        builder.Property(c => c.Site).HasMaxLength(64);
        builder.Property(c => c.Reference).HasMaxLength(64);
        builder.Property(c => c.CustomerReference).HasMaxLength(64);
        builder.Property(c => c.Attempt).IsConcurrencyToken();
        builder.Property(c => c.ProviderId).IsConcurrencyToken();
        builder.HasIndex(c => new { c.Site, c.ProviderId, c.CheckAfterUtc });
    }
}
