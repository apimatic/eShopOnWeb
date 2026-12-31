using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class IdentityShopperContactService : IShopperContactService
{
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityShopperContactService(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> GetEmailAsync(string userName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var user = await _userManager.FindByNameAsync(userName);
        return string.IsNullOrWhiteSpace(user?.Email) ? null : user.Email;
    }
}
