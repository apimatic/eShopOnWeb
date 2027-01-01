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

        const string adminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        if (!await roleManager.RoleExistsAsync(adminRole))
            await roleManager.CreateAsync(new IdentityRole(adminRole));

        await EnsureUserAsync("demouser@microsoft.com", "b2858aab-e4a6-4b83-b609-feb063ab2c80");
        var adminUser = await EnsureUserAsync("admin@microsoft.com", "3118681a-9e3c-42db-97ed-1f4e3fc52966");
        if (!await userManager.IsInRoleAsync(adminUser, adminRole))
            await userManager.AddToRoleAsync(adminUser, adminRole);

        async Task<ApplicationUser> EnsureUserAsync(string email, string demoId)
        {
            var existing = await userManager.FindByNameAsync(email);
            if (existing != null)
                return existing;

            var user = new ApplicationUser { UserName = email, Email = email };
            // Keep external references stable across restarts of the in-memory demo.
            if (identityDbContext.Database.IsInMemory())
                user.Id = demoId;

            var result = await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded)
                throw new System.InvalidOperationException("Could not seed the demo account.");
            return user;
        }
    }
}
