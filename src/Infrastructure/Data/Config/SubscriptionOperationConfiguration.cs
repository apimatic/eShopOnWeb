using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionOperationConfiguration : IEntityTypeConfiguration<SubscriptionOperation>
{
    public void Configure(EntityTypeBuilder<SubscriptionOperation> builder)
    {
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Site).IsRequired().HasMaxLength(128);
        builder.Property(x => x.IdentityUserId).IsRequired().HasMaxLength(450);
        builder.Property(x => x.ProductHandle).IsRequired().HasMaxLength(128);
        builder.HasIndex(x => new { x.Site, x.IdentityUserId, x.ProductHandle }).IsUnique();
    }
}
