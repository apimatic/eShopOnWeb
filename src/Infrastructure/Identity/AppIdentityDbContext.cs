using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<StudioClaim> StudioClaims => Set<StudioClaim>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Customize the ASP.NET Identity model and override the defaults if needed.
        // For example, you can rename the ASP.NET Identity table names and more.
        // Add your customizations after calling base.OnModelCreating(builder);
        builder.Entity<StudioClaim>(b =>
        {
            b.HasKey(c => c.Key);
            b.Property(c => c.Key).HasMaxLength(StudioClaim.KeyMaxLength);
            b.Property(c => c.UserId).HasMaxLength(450).IsRequired();
            b.Property(c => c.Kind).HasMaxLength(40).IsRequired();
            b.Property(c => c.Status).HasMaxLength(20).IsRequired();
            b.Property(c => c.ProviderRef).HasMaxLength(100);
            b.HasIndex(c => c.UserId);
        });
    }
}
