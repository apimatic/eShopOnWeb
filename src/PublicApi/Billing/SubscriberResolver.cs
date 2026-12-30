using System;
using System.Linq;
using System.Net.Mail;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriberResolver
{
    /// <summary>Resolves the authenticated caller into the billing identity; throws <see cref="BillingException"/> (401) when unknown.</summary>
    Task<Subscriber> ResolveAsync(ClaimsPrincipal principal);
}

/// <summary>
/// Builds the billing identity from the JWT. The token's only identity claim is <see cref="ClaimTypes.Name"/>
/// (see <c>IdentityTokenClaimService</c>), which carries the user name as typed at login. It is resolved
/// against the Identity store to its canonical user name and e-mail, so the Maxio customer reference is the
/// same however the user cased their login. The Identity row's GUID is deliberately NOT used as the key:
/// with the in-memory store it changes on every restart, which would create a new Maxio customer each run.
/// </summary>
public sealed class SubscriberResolver : ISubscriberResolver
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriberResolver(UserManager<ApplicationUser> userManager) => _userManager = userManager;

    public async Task<Subscriber> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(BillingErrorKind.Unauthorized, "The access token carries no user identity.");

        var user = await _userManager.FindByNameAsync(name);
        if (user is null)
            throw new BillingException(BillingErrorKind.Unauthorized, "The access token's user is not known to this shop.");

        var canonicalName = (user.UserName ?? name).Trim();
        var reference = canonicalName.ToLowerInvariant();
        var email = FirstValidEmail(user.Email, canonicalName)
            ?? throw new BillingException(BillingErrorKind.InvalidRequest, "Your account has no e-mail address; one is required to subscribe.");

        var (first, last) = NamesFrom(email);
        return new Subscriber(reference, email, first, last);
    }

    private static string? FirstValidEmail(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && MailAddress.TryCreate(c.Trim(), out _))?.Trim();

    /// <summary>
    /// The Identity store holds no personal names, but Maxio requires first and last name. They are derived
    /// from the e-mail local part ("jane.doe@x" → "Jane" / "Doe"); a single-token local part gets the
    /// placeholder last name "Customer".
    /// </summary>
    private static (string First, string Last) NamesFrom(string email)
    {
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (Cap(parts[0]), "Customer"),
            _ => (Cap(parts[0]), Cap(string.Join(" ", parts.Skip(1)))),
        };
    }
}
