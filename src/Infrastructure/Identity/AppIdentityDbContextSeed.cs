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

        const string administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        if (!await roleManager.RoleExistsAsync(administrators))
        {
            await roleManager.CreateAsync(new IdentityRole(administrators));
        }

        await EnsureUserAsync("demouser@microsoft.com", "45ea347e-8cd3-4491-873c-891297d8f34b");
        var adminUser = await EnsureUserAsync("admin@microsoft.com", "23421b7d-b814-4afc-9705-34ccd86ca9dd");
        if (adminUser != null && !await userManager.IsInRoleAsync(adminUser, administrators))
        {
            await userManager.AddToRoleAsync(adminUser, administrators);
        }

        async Task<ApplicationUser?> EnsureUserAsync(string email, string demoId)
        {
            var existing = await userManager.FindByNameAsync(email);
            if (existing != null) return existing;

            var user = new ApplicationUser { UserName = email, Email = email };
            // Keep external billing references stable when the in-memory store is recreated.
            if (identityDbContext.Database.IsInMemory()) user.Id = demoId;
            var result = await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
            return result.Succeeded ? user : null;
        }
    }
}
