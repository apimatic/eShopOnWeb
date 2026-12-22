using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Design-time factory so <c>dotnet ef migrations add</c> can build the
/// <see cref="AppIdentityDbContext"/> model without running the host (the app itself registers
/// the context through Infrastructure/Dependencies.ConfigureServices at runtime). The connection
/// string is never used to connect during <c>migrations add</c>; it mirrors the repository default.
/// </summary>
public class AppIdentityDbContextFactory : IDesignTimeDbContextFactory<AppIdentityDbContext>
{
    public AppIdentityDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer(@"Server=(localdb)\mssqllocaldb;Integrated Security=true;Initial Catalog=Microsoft.eShopOnWeb.Identity;")
            .Options;

        return new AppIdentityDbContext(options);
    }
}