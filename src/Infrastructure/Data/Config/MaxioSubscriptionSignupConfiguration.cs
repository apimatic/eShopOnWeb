using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioSubscriptionSignupConfiguration : IEntityTypeConfiguration<MaxioSubscriptionSignup>
{
    public void Configure(EntityTypeBuilder<MaxioSubscriptionSignup> builder)
    {
        builder.ToTable("MaxioSubscriptionSignup");
        builder.HasKey(x => x.UserId);

        builder.Property(x => x.UserId).HasMaxLength(450).IsRequired();
        builder.Property(x => x.SubscriptionReference).HasMaxLength(256).IsRequired();
        builder.Property(x => x.PlanHandle).HasMaxLength(256).IsRequired();
        builder.Property(x => x.PlanName).HasMaxLength(256).IsRequired();
        builder.Property(x => x.State).HasMaxLength(64);
        builder.Property(x => x.Status).IsRequired();
        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.UpdatedAt).IsRequired();
    }
}
