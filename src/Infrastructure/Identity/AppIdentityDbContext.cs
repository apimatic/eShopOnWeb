using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Billing;


namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContext : IdentityDbContext<ApplicationUser>
{
    public AppIdentityDbContext(DbContextOptions<AppIdentityDbContext> options)
        : base(options)
    {
    }

    public DbSet<MaxioEnrollmentAttempt> MaxioEnrollmentAttempts => Set<MaxioEnrollmentAttempt>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<MaxioEnrollmentAttempt>(attempt =>
        {
            attempt.HasKey(x => new { x.SiteId, x.Reference });
            attempt.Property(x => x.Reference).HasMaxLength(100);
        });
    }
}
