using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Who is calling, taken from the bearer token and never from the request itself.</summary>
public interface ICurrentShopper
{
    /// <summary>The user name in the token, or null when it carries none.</summary>
    string? UserName { get; }

    /// <summary>Signalled when the caller goes away.</summary>
    CancellationToken RequestAborted { get; }

    /// <returns>Null when the account behind the token no longer exists.</returns>
    Task<BillingShopper?> GetAsync();
}

public class CurrentShopper : ICurrentShopper
{
    private readonly HttpContext _httpContext;
    private readonly UserManager<ApplicationUser> _userManager;

    public CurrentShopper(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContext = httpContextAccessor.HttpContext!;
        _userManager = userManager;
    }

    public string? UserName => string.IsNullOrWhiteSpace(_httpContext.User.Identity?.Name) ? null : _httpContext.User.Identity.Name;

    public CancellationToken RequestAborted => _httpContext.RequestAborted;

    public async Task<BillingShopper?> GetAsync()
    {
        var user = UserName is null ? null : await _userManager.FindByNameAsync(UserName);
        if (user?.UserName is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        return new EmailAddressAttribute().IsValid(email)
            ? new BillingShopper(user.UserName, email)
            : throw new BillingException(BillingFailure.Rejected, "An email address is required on the account to subscribe.");
    }
}
