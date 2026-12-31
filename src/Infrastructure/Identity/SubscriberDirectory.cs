using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class SubscriberDirectory : ISubscriberDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName == null)
        {
            return null;
        }

        // Keyed on the user name, like baskets and orders. The normalized form matters: tokens carry the name as
        // typed at login, and logins are case-insensitive. The Id is no alternative, as re-seeding changes it.
        return new Subscriber(user.NormalizedUserName ?? _userManager.NormalizeName(user.UserName)!, user.Email ?? user.UserName);
    }
}
