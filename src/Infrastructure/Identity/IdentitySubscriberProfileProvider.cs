using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentitySubscriberProfileProvider : ISubscriberProfileProvider
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberProfileProvider(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriberProfile?> FindAsync(string userName, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = user.Email ?? userName;

        // eShop accounts have no name fields, but billing customers require both.
        return new SubscriberProfile(userName, email, email.Split('@')[0], "(eShopOnWeb)");
    }
}
