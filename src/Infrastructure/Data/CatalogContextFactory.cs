using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Design-time factory used by the EF Core tooling (`dotnet ef migrations add ...`) to model
/// <see cref="CatalogContext"/> without booting a host project. It is never used at runtime —
/// the application registers <see cref="CatalogContext"/> through
/// <see cref="Dependencies.ConfigureServices"/> — and `migrations add` does not connect to the
/// database, so the connection string below only has to be a well-formed SQL Server one.
/// </summary>
public class CatalogContextFactory : IDesignTimeDbContextFactory<CatalogContext>
{
    public CatalogContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer(@"Server=(localdb)\mssqllocaldb;Integrated Security=true;Initial Catalog=Microsoft.eShopOnWeb.CatalogDb;")
            .Options;

        return new CatalogContext(options);
    }
}