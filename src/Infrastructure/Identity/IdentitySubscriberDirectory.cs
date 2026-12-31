using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentitySubscriberDirectory : ISubscriberDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null) return null;

        // Accounts are registered with the email address as the user name.
        return new Subscriber(user.UserName, string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email);
    }
}
