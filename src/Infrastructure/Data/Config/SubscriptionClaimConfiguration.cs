using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionClaimConfiguration : IEntityTypeConfiguration<SubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<SubscriptionClaim> builder)
    {
        builder.HasKey(c => c.Key);

        // Fits a user digest plus a plan handle, within SQL Server's clustered key limit.
        builder.Property(c => c.Key)
            .HasMaxLength(450);

        builder.Property(c => c.Status)
            .IsRequired();

        builder.Property(c => c.OwnerToken)
            .IsConcurrencyToken();

        builder.Property(c => c.UpdatedAt)
            .IsRequired();
    }
}
