using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// Design-time factory for the EF Core tools (dotnet ef): builds the CatalogContext model
/// without running the host application, so migrations can be generated even when the
/// startup project's composition (which fails fast on missing Maxio configuration) is not
/// available at design time. Runtime registration remains
/// <see cref="Dependencies.ConfigureServices"/> — this factory only serves tooling.
/// </summary>
/// <remarks>
/// <c>migrations add</c> never opens a connection. For tooling that does connect
/// (<c>database update</c>), the connection string comes from the standard
/// <c>ConnectionStrings__CatalogConnection</c> environment override, falling back to the
/// repository's documented LocalDB default (the same default as appsettings.json).
/// </remarks>
public class CatalogContextDesignTimeFactory : IDesignTimeDbContextFactory<CatalogContext>
{
    public CatalogContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__CatalogConnection")
            ?? "Server=(localdb)\\mssqllocaldb;Integrated Security=true;Initial Catalog=Microsoft.eShopOnWeb.CatalogDb;";

        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseSqlServer(connectionString)
            .Options;

        return new CatalogContext(options);
    }
}