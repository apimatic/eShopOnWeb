using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class ClaimConfiguration : IEntityTypeConfiguration<Claim>
{
    public void Configure(EntityTypeBuilder<Claim> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(450).ValueGeneratedNever();
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(32);
        builder.Property(c => c.UserId).IsRequired().HasMaxLength(256);
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(512);
        builder.Property(c => c.ProductHandle).HasMaxLength(512);
        builder.Property(c => c.State).IsRequired().HasMaxLength(32);
    }
}
