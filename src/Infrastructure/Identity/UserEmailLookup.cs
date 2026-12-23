using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class UserEmailLookup : IUserEmailLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public UserEmailLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> GetEmailAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        return user?.Email;
    }
}
