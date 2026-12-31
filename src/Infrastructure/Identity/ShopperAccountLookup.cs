using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class ShopperAccountLookup : IShopperAccountLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperAccountLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<ShopperAccount?> FindByUserNameAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);

        return user?.UserName is null ? null : new ShopperAccount(user.UserName, user.Email ?? user.UserName);
    }
}
