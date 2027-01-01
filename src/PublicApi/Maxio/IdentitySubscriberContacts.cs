using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class IdentitySubscriberContacts : ISubscriberContacts
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentitySubscriberContacts(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> GetEmailAsync(string userName, CancellationToken ct)
    {
        var user = await _userManager.FindByNameAsync(userName);
        if (!string.IsNullOrWhiteSpace(user?.Email)) return user!.Email;
        return userName.Contains('@') ? userName : null;
    }
}
