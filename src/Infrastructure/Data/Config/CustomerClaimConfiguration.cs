using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class CustomerClaimConfiguration : IEntityTypeConfiguration<CustomerClaim>
{
    public void Configure(EntityTypeBuilder<CustomerClaim> builder)
    {
        builder.HasKey(c => c.UserId);
        builder.Property(c => c.UserId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(255);
        builder.Property(c => c.Status).IsRequired();
        builder.HasIndex(c => c.Reference).IsUnique();
    }
}
