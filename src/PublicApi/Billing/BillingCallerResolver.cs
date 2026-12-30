using System;
using System.Globalization;
using System.Linq;
using System.Net.Mail;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The authenticated caller of a billing endpoint, and the abort token of their request.</summary>
public sealed record BillingCaller(BillingCustomer Customer, CancellationToken RequestAborted);

/// <summary>
/// Maps the JWT identity (its <see cref="ClaimTypes.Name"/>, the eShopOnWeb user name) to the billing customer.
/// The customer reference is derived from the user name only — never from a value the request body supplies.
/// </summary>
public sealed class BillingCallerResolver
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MaxioSettings _settings;

    public BillingCallerResolver(UserManager<ApplicationUser> userManager, IOptions<MaxioSettings> settings)
    {
        _userManager = userManager;
        _settings = settings.Value;
    }

    public async Task<BillingCaller> ResolveAsync(ClaimsPrincipal principal, CancellationToken requestAborted)
    {
        var userName = principal.Identity?.Name?.Trim();
        if (string.IsNullOrEmpty(userName))
            throw new BillingException(401, "unauthenticated", "The bearer token does not identify a user.");

        var user = await _userManager.FindByNameAsync(userName);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : (IsEmail(userName) ? userName : null);
        if (email is null)
            throw BillingException.BadRequest("email_required", "Your account needs an email address before you can subscribe.");

        var (firstName, lastName) = NamesFromEmail(email);
        var reference = _settings.CustomerReferencePrefix + userName.ToLowerInvariant();
        return new BillingCaller(new BillingCustomer(reference, email, firstName, lastName), requestAborted);
    }

    private static bool IsEmail(string value) => MailAddress.TryCreate(value, out var address) && address.Address == value;

    /// <summary>eShopOnWeb users carry no names; Maxio requires both, so derive them from the email's local part.</summary>
    private static (string FirstName, string LastName) NamesFromEmail(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(['.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(p.ToLowerInvariant()))
            .ToArray();
        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (parts[0], "Customer"),
            _ => (parts[0], string.Join(' ', parts.Skip(1))),
        };
    }
}
