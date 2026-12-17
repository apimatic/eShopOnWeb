using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionClaimConfiguration : IEntityTypeConfiguration<MaxioSubscriptionClaim>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionClaim> builder)
    {
        builder.ToTable("MaxioSubscriptionClaims");

        builder.HasKey(x => new { x.UserId, x.ProductHandle });

        builder.Property(x => x.UserId).HasMaxLength(256).IsRequired();
        builder.Property(x => x.ProductHandle).HasMaxLength(256).IsRequired();
        builder.Property(x => x.Reference).HasMaxLength(256).IsRequired();
        builder.Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsRequired();

        builder.HasIndex(x => x.Reference).IsUnique();
    }
}
