using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class MaxioCustomerLinkConfiguration : IEntityTypeConfiguration<MaxioCustomerLink>
{
    public void Configure(EntityTypeBuilder<MaxioCustomerLink> builder)
    {
        builder.HasKey(link => link.Username);
        builder.Property(link => link.Username).HasMaxLength(256).IsRequired();
        builder.Property(link => link.CustomerId).IsRequired();
        builder.Property(link => link.CreatedAt).IsRequired();
    }
}
