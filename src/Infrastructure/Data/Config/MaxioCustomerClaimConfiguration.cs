using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerClaimConfiguration : IEntityTypeConfiguration<MaxioCustomerClaim>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerClaim> builder)
    {
        // The app user id is the primary key: the store (including the EF InMemory
        // provider) refuses a second claim, which is what makes the ensure-customer
        // step idempotent under concurrent requests.
        builder.HasKey(c => c.UserId);

        builder.Property(c => c.UserId)
            .IsRequired()
            .HasMaxLength(256);
    }
}