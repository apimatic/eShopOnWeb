using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityUserEmailLookup : IUserEmailLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityUserEmailLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string> GetEmailAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);

        return string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email;
    }
}
