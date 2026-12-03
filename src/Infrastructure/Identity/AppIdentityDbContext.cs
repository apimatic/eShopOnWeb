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
            b.ToTable("StudioClaims");
            b.HasKey(c => new { c.Kind, c.ClaimKey });
            b.Property(c => c.Kind).HasMaxLength(40);
            b.Property(c => c.ClaimKey).HasMaxLength(300);
            b.Property(c => c.UserName).HasMaxLength(256).IsRequired();
            b.Property(c => c.State).HasMaxLength(16).IsRequired();
            b.HasIndex(c => new { c.Kind, c.MindbodyBookingId });
        });
    }
}
