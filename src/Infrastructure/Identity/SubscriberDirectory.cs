using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class SubscriberDirectory : ISubscriberDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindByUserNameAsync(string userName)
    {
        // The token carries the user name as typed at sign-in; use the stored one so casing cannot split an account.
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        return new Subscriber(user.UserName, string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }
}
