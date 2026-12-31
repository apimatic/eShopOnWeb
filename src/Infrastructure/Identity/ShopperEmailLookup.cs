using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class ShopperEmailLookup : IShopperEmailLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public ShopperEmailLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> FindEmailAsync(string userName) =>
        (await _userManager.FindByNameAsync(userName))?.Email;
}
