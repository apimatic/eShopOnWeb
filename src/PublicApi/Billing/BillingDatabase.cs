using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingDatabase
{
    /// <summary>Creates the claim tables. They share the catalog database, so EnsureCreated would be a no-op there.</summary>
    public static void EnsureCreated(BillingContext context)
    {
        if (!context.Database.IsRelational())
        {
            context.Database.EnsureCreated();
            return;
        }
        var creator = context.GetService<IRelationalDatabaseCreator>();
        if (!creator.Exists()) creator.Create();
        try { creator.CreateTables(); }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 2714) { /* tables already exist */ }
    }
}
