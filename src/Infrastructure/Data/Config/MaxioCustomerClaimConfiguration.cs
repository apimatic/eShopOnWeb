using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        // The primary key IS the duplicate-prevention claim: EF Core primary keys are enforced
        // by both the InMemory and SqlServer providers (unique indexes are not enforced by
        // InMemory), so the second concurrent claim is refused with a DbUpdateException.
        builder.HasKey(c => c.UserId);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(450);
    }
}