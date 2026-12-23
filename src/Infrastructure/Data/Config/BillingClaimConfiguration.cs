using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        // The reference IS the primary key: the key constraint is what refuses a second claim for the same
        // provider write. (A primary key is enforced by every provider, including the in-memory one.)
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(c => c.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.PlanHandle)
            .HasMaxLength(256);

        // Guards updates and deletes: a claim that was released or taken over cannot be changed by a
        // caller still holding the old copy.
        builder.Property(c => c.ClaimToken)
            .IsConcurrencyToken();

        builder.HasIndex(c => c.BuyerId);
    }
}
