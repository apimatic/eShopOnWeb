using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Resolves subscribers from ASP.NET Core Identity accounts.
/// </summary>
public class IdentitySubscriberDirectory : ISubscriberDirectory
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<Subscriber?> FindByUserNameAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (user?.UserName is null)
        {
            return null;
        }

        // The stored user name is the buyer id: it is what baskets and orders are keyed on and,
        // unlike the casing a user happens to type at sign-in, it never varies between tokens.
        // (The account's database id is not used because it is regenerated whenever the in-memory
        // identity store is re-seeded, which would orphan the shopper's billing customer.)
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        return new Subscriber(user.UserName, email);
    }
}
