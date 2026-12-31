using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentitySubscriberLookup : ISubscriberLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindByUserNameAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        // The user name is what identifies a buyer elsewhere in eShopOnWeb (baskets, orders). Its normalized form is used
        // because tokens carry the name as typed at login. Accounts are registered with their email as user name.
        return new Subscriber(user.NormalizedUserName ?? _userManager.NormalizeName(user.UserName)!, user.Email ?? user.UserName!);
    }
}
