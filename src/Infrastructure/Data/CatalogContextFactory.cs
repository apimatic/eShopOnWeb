using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Design-time-only factory so `dotnet ef migrations add` works from the repo root.
/// The connection string is never used to connect during migration scaffolding.
/// </summary>
public sealed class CatalogContextFactory : IDesignTimeDbContextFactory<CatalogContext>
{
    public CatalogContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=eShopOnWeb.DesignTime;Trusted_Connection=True;")
            .Options;
        return new CatalogContext(options);
    }
}
