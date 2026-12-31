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

        var inMemory = identityDbContext.Database.IsInMemory();
        await EnsureUserAsync(userManager, "demouser@microsoft.com",
            inMemory ? "a53fdfe6-720c-455b-9402-90fc4d0824c7" : null);

        var adminUser = await EnsureUserAsync(userManager, "admin@microsoft.com",
            inMemory ? "7a389145-27a0-41d8-987b-44eff9648a6d" : null);
        if (adminUser != null)
        {
            await userManager.AddToRoleAsync(adminUser, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
        }
    }

    private static async Task<ApplicationUser?> EnsureUserAsync(UserManager<ApplicationUser> users, string email, string? demoId)
    {
        var existing = await users.FindByNameAsync(email);
        if (existing is not null)
        {
            return existing;
        }

        var user = new ApplicationUser { UserName = email, Email = email };
        if (demoId is not null)
        {
            // Keep the sandbox account's billing reference stable across in-memory restarts.
            user.Id = demoId;
        }

        var result = await users.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
        return result.Succeeded ? user : await users.FindByNameAsync(email);
    }
}
