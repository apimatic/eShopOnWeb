using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioResourceMapping> MaxioResourceMappings => Set<MaxioResourceMapping>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<MaxioResourceMapping>(entity =>
        {
            entity.HasKey(mapping => mapping.Key);
            entity.Property(mapping => mapping.Key).HasMaxLength(64);
            entity.Property(mapping => mapping.UserId).HasMaxLength(450).IsRequired();
            entity.Property(mapping => mapping.ResourceType).HasMaxLength(20).IsRequired();
            entity.Property(mapping => mapping.Reference).HasMaxLength(200).IsRequired();
            entity.Property(mapping => mapping.ProductHandle).HasMaxLength(150);
            entity.Property(mapping => mapping.ApiBaseUrl).HasMaxLength(500).IsRequired();
            entity.HasIndex(mapping => new { mapping.ApiBaseUrl, mapping.Reference }).IsUnique();
            entity.HasIndex(mapping => new { mapping.UserId, mapping.ResourceType });
            entity.HasOne<ApplicationUser>().WithMany()
                .HasForeignKey(mapping => mapping.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
    }
}
