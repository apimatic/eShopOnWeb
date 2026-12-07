using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingRequestClaimConfiguration : IEntityTypeConfiguration<BillingRequestClaim>
{
    public void Configure(EntityTypeBuilder<BillingRequestClaim> builder)
    {
        builder.HasKey(c => c.ClaimKey);

        builder.Property(c => c.ClaimKey)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(c => c.Operation)
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(c => c.CallerId)
            .HasMaxLength(450)
            .IsRequired();

        builder.Property(c => c.Reference)
            .HasMaxLength(512);

        builder.Property(c => c.ProviderResult)
            .HasMaxLength(512);
    }
}
