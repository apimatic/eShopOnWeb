using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscriptionAccountConfiguration : IEntityTypeConfiguration<SubscriptionAccount>
{
    public void Configure(EntityTypeBuilder<SubscriptionAccount> builder)
    {
        builder.HasKey(x => x.Id);

        builder.Property(x => x.UserId)
            .IsRequired()
            .HasMaxLength(450);

        builder.HasIndex(x => x.UserId)
            .IsUnique();

        builder.Property(x => x.UserName)
            .HasMaxLength(256);

        builder.Property(x => x.PlanHandle)
            .HasMaxLength(255);

        builder.Property(x => x.PlanName)
            .HasMaxLength(255);

        builder.Property(x => x.IntervalUnit)
            .HasMaxLength(32);

        builder.Property(x => x.State)
            .HasMaxLength(64);
    }
}
