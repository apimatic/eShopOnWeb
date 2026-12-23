using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContextSeed
{
    public static async Task SeedAsync(AppIdentityDbContext identityDbContext, UserManager<ApplicationUser> userManager, RoleManager<IdentityRole> roleManager)
    {

        if (identityDbContext.Database.IsSqlServer())
        {
            identityDbContext.Database.Migrate();
        }

        await roleManager.CreateAsync(new IdentityRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS));

        await EnsureUserAsync("demouser@microsoft.com", "85568acb-014c-49be-a3ba-e52340f5cd90");
        var adminUser = await EnsureUserAsync("admin@microsoft.com", "59e87c27-d342-49c5-b843-b2795404519f");
        if (adminUser != null && !await userManager.IsInRoleAsync(adminUser, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS))
        {
            await userManager.AddToRoleAsync(adminUser, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
        }

        async Task<ApplicationUser?> EnsureUserAsync(string email, string sampleId)
        {
            var existing = await userManager.FindByNameAsync(email);
            if (existing != null)
                return existing;

            var user = new ApplicationUser { UserName = email, Email = email };
            // Keep sample accounts linked to the same external customers across in-memory restarts.
            if (identityDbContext.Database.IsInMemory())
                user.Id = sampleId;

            await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
            return await userManager.FindByNameAsync(email);
        }
    }
}
