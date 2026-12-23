using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Identity;

public class BillingClaimMigrationTests
{
    [Fact]
    public void GeneratesSqlForDurableClaimsWithoutConnectingToSqlServer()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=MigrationTest;Integrated Security=true")
            .Options;
        using var db = new AppIdentityDbContext(options);
        var script = db.GetService<IMigrator>().GenerateScript("20201202111612_InitialIdentityModel");

        Assert.Contains("CREATE TABLE [BillingClaims]", script);
        Assert.Contains("PRIMARY KEY ([Reference])", script);
        Assert.Contains("WHERE [ProviderId] IS NULL", script);
    }
}
