using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Design-time factory used by the EF Core tooling (dotnet ef migrations add) to build
/// the <see cref="CatalogContext"/> model without booting the host application. No
/// database connection is made when generating migrations.
/// </summary>
public class CatalogContextFactory : IDesignTimeDbContextFactory<CatalogContext>
{
    public CatalogContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<CatalogContext>();
        optionsBuilder.UseSqlServer();

        return new CatalogContext(optionsBuilder.Options);
    }
}