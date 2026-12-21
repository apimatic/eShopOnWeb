using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        builder.ToTable("MaxioCustomerClaims");

        // The deterministic Maxio customer reference IS the primary key: a duplicate claim is
        // refused by the store itself (a PK violation is enforced by every EF provider,
        // including the in-memory one — a unique index may not be). See plan §5 row 9.
        builder.HasKey(c => c.Reference);

        builder.Property(c => c.Reference)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(c => c.UserName)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.Email)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(c => c.FirstName)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(c => c.LastName)
            .IsRequired()
            .HasMaxLength(128);

        // Lookup by user (diagnostics/ops); the claim path itself goes through the PK.
        builder.HasIndex(c => c.UserName);
    }
}