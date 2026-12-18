using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class BillingCustomerConfiguration : IEntityTypeConfiguration<BillingCustomer>
{
    public void Configure(EntityTypeBuilder<BillingCustomer> builder)
    {
        builder.HasKey(customer => customer.Id);
        builder.Property(customer => customer.UserId).IsRequired().HasMaxLength(450);
        builder.Property(customer => customer.MaxioReference).HasMaxLength(450);
        builder.HasIndex(customer => customer.UserId).IsUnique();
    }
}
