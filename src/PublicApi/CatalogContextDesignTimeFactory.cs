using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi;

/// <summary>
/// Gives EF tooling a relational provider without starting the API or connecting to LocalDB.
/// The connection string is only used to construct the SQL Server model for migrations.
/// </summary>
public sealed class CatalogContextDesignTimeFactory : IDesignTimeDbContextFactory<CatalogContext>
{
    public CatalogContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer("Server=(localdb)\\mssqllocaldb;Integrated Security=true;Initial Catalog=CatalogDesignTime;")
            .Options;

        return new CatalogContext(options);
    }
}
