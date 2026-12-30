using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The contact details a new Maxio customer is created with.</summary>
public record BillingCustomerProfile(string FirstName, string LastName, string Email);

/// <summary>Looks up the contact details of an eShopOnWeb user, for creating their Maxio customer.</summary>
public interface IBillingCustomerDirectory
{
    Task<BillingCustomerProfile> GetProfileAsync(string userName);
}

/// <summary>
/// Reads the profile from ASP.NET Core Identity. eShopOnWeb users carry only a user name and an email, so the
/// first name is the email's local part and the last name is a fixed marker of where the customer came from.
/// </summary>
public class IdentityBillingCustomerDirectory : IBillingCustomerDirectory
{
    private const string LastNameMarker = "(eShopOnWeb)";
    private readonly UserManager<ApplicationUser> _userManager;

    public IdentityBillingCustomerDirectory(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<BillingCustomerProfile> GetProfileAsync(string userName)
    {
        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email;
        if (string.IsNullOrWhiteSpace(email) && userName.Contains('@'))
            email = userName;

        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(BillingFailure.InvalidRequest,
                "Your account has no email address, which is required to set up billing.");

        var at = email.IndexOf('@');
        var firstName = at > 0 ? email[..at] : email;
        return new BillingCustomerProfile(firstName, LastNameMarker, email.Trim());
    }
}
