using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class ShopperDirectory : IShopperDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Shopper?> FindAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);

        // Registration uses the email address as the user name.
        return user is null ? null : new Shopper(user.UserName!, user.Email ?? user.UserName!);
    }
}
