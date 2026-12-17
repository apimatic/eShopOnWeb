using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerMappingConfiguration : IEntityTypeConfiguration<MaxioCustomerMapping>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerMapping> builder)
    {
        builder.ToTable("MaxioCustomers");
        builder.HasKey(x => x.UserIdentity);
        builder.Property(x => x.UserIdentity).HasMaxLength(256).IsRequired();
        builder.Property(x => x.Reference).HasMaxLength(256).IsRequired();
        builder.Property(x => x.State).HasMaxLength(32).IsRequired();
        builder.HasIndex(x => x.Reference).IsUnique();
    }
}
