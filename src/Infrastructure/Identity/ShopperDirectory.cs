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

    public async Task<Shopper?> FindByUserNameAsync(string userName)
    {
        // The lookup ignores case; the stored name is returned so the same user always maps the same way.
        var user = await _userManager.FindByNameAsync(userName);
        return user?.UserName is null ? null : new Shopper(user.UserName, user.Email);
    }
}
