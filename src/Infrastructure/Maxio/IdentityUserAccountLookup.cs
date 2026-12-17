using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class IdentityUserAccountLookup : IUserAccountLookup
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityUserAccountLookup(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<SubscriberProfile?> FindByUserNameAsync(
        string userName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var resolvedUserName = string.IsNullOrWhiteSpace(user.UserName) ? userName : user.UserName;
        var email = string.IsNullOrWhiteSpace(user.Email) ? resolvedUserName : user.Email;
        var (firstName, lastName) = DeriveNames(email, resolvedUserName);
        return new SubscriberProfile
        {
            UserName = resolvedUserName,
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };
    }

    private static (string FirstName, string LastName) DeriveNames(string email, string userName)
    {
        var source = string.IsNullOrWhiteSpace(email) ? userName : email;
        var localPart = source.Split('@', 2)[0].Trim();
        var parts = localPart
            .Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToArray();

        if (parts.Length == 0)
        {
            return ("eShop", "User");
        }

        if (parts.Length == 1)
        {
            return (parts[0], "User");
        }

        return (parts[0], string.Join(" ", parts.Skip(1)));
    }
}
