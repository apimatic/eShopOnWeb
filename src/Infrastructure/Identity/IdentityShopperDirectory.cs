using System.Net.Mail;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityShopperDirectory : IShopperDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityShopperDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> FindEmailAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (!string.IsNullOrWhiteSpace(user?.Email))
        {
            return user.Email;
        }

        // Shoppers sign in with their email address, so the name itself is the fallback.
        return MailAddress.TryCreate(userName, out var address) && address.Address == userName ? userName : null;
    }
}
