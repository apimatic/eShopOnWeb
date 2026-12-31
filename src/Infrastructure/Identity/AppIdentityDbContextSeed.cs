using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class AppIdentityDbContextSeed
{
    public const string DemoUserName = "demouser@microsoft.com";
    public const string DemoAdminName = "admin@microsoft.com";

    public static async Task SeedAsync(AppIdentityDbContext identityDbContext, UserManager<ApplicationUser> userManager, RoleManager<IdentityRole> roleManager)
    {

        if (identityDbContext.Database.IsSqlServer())
        {
            identityDbContext.Database.Migrate();
        }

        var adminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        if (!await roleManager.RoleExistsAsync(adminRole))
        {
            await roleManager.CreateAsync(new IdentityRole(adminRole));
        }

        // Keep sandbox references for the built-in accounts stable across demo runs.
        var useStableIds = identityDbContext.Database.IsInMemory();
        await FindOrCreateUserAsync(userManager, DemoUserName, useStableIds ? "eshop-demo-shopper" : null);
        var adminUser = await FindOrCreateUserAsync(userManager, DemoAdminName, useStableIds ? "eshop-demo-admin" : null);
        if (adminUser != null && !await userManager.IsInRoleAsync(adminUser, adminRole))
        {
            await userManager.AddToRoleAsync(adminUser, adminRole);
        }
    }

    private static async Task<ApplicationUser?> FindOrCreateUserAsync(UserManager<ApplicationUser> userManager,
        string userName, string? stableId)
    {
        var existing = await userManager.FindByNameAsync(userName);
        if (existing is not null)
        {
            return existing;
        }

        var user = new ApplicationUser { UserName = userName, Email = userName };
        if (stableId is not null)
        {
            user.Id = stableId;
        }

        var result = await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
        return result.Succeeded ? user : await userManager.FindByNameAsync(userName);
    }
}
