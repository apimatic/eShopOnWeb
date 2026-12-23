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

        var adminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
        if (!await roleManager.RoleExistsAsync(adminRole))
            await roleManager.CreateAsync(new IdentityRole(adminRole));

        await SeedUserAsync("demouser@microsoft.com", "8c8bf93c-a408-4e01-a26b-7bf4f23e97dc");
        var adminUser = await SeedUserAsync("admin@microsoft.com", "e9db8d9a-4da5-47ca-a6ef-b3dbf47eda30");
        if (adminUser != null && !await userManager.IsInRoleAsync(adminUser, adminRole))
            await userManager.AddToRoleAsync(adminUser, adminRole);

        async Task<ApplicationUser?> SeedUserAsync(string email, string demoId)
        {
            var existing = await userManager.FindByNameAsync(email);
            if (existing != null)
                return existing;

            var user = new ApplicationUser { UserName = email, Email = email };
            // Retain demo billing references across in-memory restarts. Persistent
            // Identity stores continue to generate their own IDs.
            if (identityDbContext.Database.IsInMemory())
                user.Id = demoId;

            var result = await userManager.CreateAsync(user, AuthorizationConstants.DEFAULT_PASSWORD);
            return result.Succeeded ? user : null;
        }
    }
}
