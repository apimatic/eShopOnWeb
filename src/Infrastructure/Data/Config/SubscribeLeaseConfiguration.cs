using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class SubscribeLeaseConfiguration : IEntityTypeConfiguration<SubscribeLease>
{
    public void Configure(EntityTypeBuilder<SubscribeLease> builder)
    {
        builder.ToTable("SubscribeLease");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(450).IsRequired();
        builder.Property(l => l.CreatedUtc).IsRequired();
    }
}
