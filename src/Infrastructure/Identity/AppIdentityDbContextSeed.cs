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

        await SeedUserAsync("demouser@microsoft.com", "b7578ff2-1009-4e9a-ae8f-07523c26dc1f");
        var adminUser = await SeedUserAsync("admin@microsoft.com", "1b040839-10ed-4a37-935b-7481e3fc0314");
        if (adminUser != null)
        {
            await userManager.AddToRoleAsync(adminUser, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
        }

        async Task<ApplicationUser?> SeedUserAsync(string email, string demoId)
        {
            var existing = await userManager.FindByNameAsync(email);
            if (existing != null)
                return existing;

            var user = new ApplicationUser { UserName = email, Email = email };
            // Recreating the demo database should still identify the same sandbox shoppers.
            if (identityDbContext.Database.IsInMemory())
                user.Id = demoId;
            var result = await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
            return result.Succeeded ? user : null;
        }
    }
}
