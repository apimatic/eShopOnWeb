using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The key IS the duplicate guard: it is derived from what the claim is for and never generated,
        // so the store refuses a second claim for the same thing. A primary key (unlike a unique index)
        // is also enforced by the in-memory provider.
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id)
            .HasMaxLength(BillingClaim.MaxKeyLength)
            .ValueGeneratedNever();

        builder.Property(c => c.BuyerId)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(BillingClaim.MaxKeyLength);

        builder.Property(c => c.ProductHandle)
            .HasMaxLength(BillingClaim.MaxKeyLength);

        // Updates and deletes carry the stamp they read; the store refuses them if it has changed since.
        builder.Property(c => c.ConcurrencyStamp)
            .IsRequired()
            .HasMaxLength(32)
            .IsConcurrencyToken();

        builder.HasIndex(c => c.BuyerId);
    }
}
