using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingClaimConfiguration : IEntityTypeConfiguration<BillingClaim>
{
    public void Configure(EntityTypeBuilder<BillingClaim> builder)
    {
        builder.ToTable("BillingClaims");

        // The primary key IS the duplicate guard: every provider (SQL Server and EF InMemory alike) refuses a
        // second row with the same key.
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key)
            .HasMaxLength(450)
            .IsRequired();

        builder.Property(c => c.State)
            .HasConversion<string>()
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(c => c.Version)
            .IsConcurrencyToken()
            .IsRequired();
    }
}
