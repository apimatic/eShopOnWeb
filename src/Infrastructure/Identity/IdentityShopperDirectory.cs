using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityShopperDirectory : IShopperDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityShopperDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Shopper?> FindAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        return user?.UserName is null ? null : new Shopper(user.UserName, user.Email);
    }
}
