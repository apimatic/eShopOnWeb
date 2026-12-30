using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioIdentityMigrationTests
{
    [TestMethod]
    public void SqlServerMigrationScriptContainsMaxioClaimTablesWithoutConnectingToDatabase()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=eShopMaxioMigrationCheck;Trusted_Connection=True;TrustServerCertificate=True")
            .Options;
        using var context = new AppIdentityDbContext(options);

        var script = context.Database.GetService<IMigrator>().GenerateScript();

        StringAssert.Contains(script, "MaxioCustomerLinks");
        StringAssert.Contains(script, "MaxioSubscriptionClaims");
        StringAssert.Contains(script, "PK_MaxioSubscriptionClaims");
    }
}
