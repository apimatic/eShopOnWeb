using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the logged-in eShopOnWeb shopper from the JWT of the current PublicApi
/// request (the caller's identity comes from the token, per the project's auth model)
/// and maps it onto the identity used by the Maxio subscription integration.
/// </summary>
public sealed class CurrentShopperService
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentShopperService(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
    }

    public async Task<ShopperIdentity> GetAsync(CancellationToken cancellationToken = default)
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        var userName = principal?.FindFirst(ClaimTypes.Name)?.Value
                       ?? principal?.FindFirst("unique_name")?.Value
                       ?? principal?.Identity?.Name;

        if (principal?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userName))
        {
            throw new UnauthorizedAccessException("The request is not authenticated.");
        }

        var user = await _userManager.FindByNameAsync(userName)
            ?? throw new UnauthorizedAccessException($"User '{userName}' from the access token was not found.");

        var email = user.Email ?? userName;
        var (firstName, lastName) = DeriveName(email);

        return new ShopperIdentity(user.Id, user.UserName ?? userName, email, firstName, lastName);
    }

    /// <summary>
    /// Maxio customers require a first and last name. eShopOnWeb identities only carry
    /// an e-mail style user name, so derive plausible name parts from its local part.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart
            .Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(part))
            .Where(part => part.Length > 0)
            .ToList();

        var firstName = parts.Count > 0 ? parts[0] : "eShop";
        var lastName = parts.Count > 1 ? parts[1] : "Shopper";
        return (firstName, lastName);
    }
}