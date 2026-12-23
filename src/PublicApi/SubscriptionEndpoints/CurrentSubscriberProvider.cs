using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the shopper behind the current request.
/// </summary>
public interface ICurrentSubscriberProvider
{
    /// <summary>
    /// Returns the subscriber for the authenticated caller, or null when the bearer token does not
    /// map to an existing eShopOnWeb user.
    /// </summary>
    Task<Subscriber?> GetAsync(string? firstName = null, string? lastName = null);
}

/// <summary>
/// Maps the JWT of the current request to a <see cref="Subscriber"/>.
/// </summary>
/// <remarks>
/// The billing reference is the user's name, lower-cased - the same buyer identity eShopOnWeb
/// already keys baskets and orders on, and the only identity the PublicApi token carries. The
/// name is read from the user store rather than from the token so that it is canonical: tokens
/// hold the name exactly as it was typed at login, which may differ in casing.
/// </remarks>
public class CurrentSubscriberProvider : ICurrentSubscriberProvider
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentSubscriberProvider(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public async Task<Subscriber?> GetAsync(string? firstName = null, string? lastName = null)
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        var tokenName = principal?.Identity?.IsAuthenticated == true ? principal.Identity.Name : null;
        if (string.IsNullOrWhiteSpace(tokenName))
        {
            return null;
        }

        var user = await _userManager.FindByNameAsync(tokenName);
        if (user is null || string.IsNullOrWhiteSpace(user.UserName))
        {
            return null;
        }

        var reference = user.UserName.Trim().ToLowerInvariant();
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName.Trim() : user.Email.Trim();

        return new Subscriber(reference, email, firstName, lastName);
    }
}
