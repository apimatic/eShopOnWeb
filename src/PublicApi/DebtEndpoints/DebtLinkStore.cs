using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Keeps the shopper -> Spinwheel user link as an identity claim on the shopper's own account
/// (no extra table, survives restarts).
/// </summary>
public class DebtLinkStore
{
    private const string CLAIM_TYPE = "spinwheel:userId";
    // Serialises link writes so one Spinwheel user cannot be claimed by two shoppers at once.
    // A single process-wide semaphore: nothing accumulates per shopper.
    private static readonly SemaphoreSlim LinkGate = new(1, 1);

    private readonly UserManager<ApplicationUser> _userManager;

    public DebtLinkStore(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public async Task<string?> GetLinkedUserIdAsync(string shopper)
    {
        var user = await _userManager.FindByNameAsync(shopper);
        if (user is null) return null;
        var claims = await _userManager.GetClaimsAsync(user);
        return claims.FirstOrDefault(c => c.Type == CLAIM_TYPE)?.Value;
    }

    /// <summary>Returns the linked id (linking it when new); throws 409 on a conflicting link.</summary>
    public async Task LinkAsync(string shopper, string spinwheelUserId, CancellationToken ct)
    {
        await LinkGate.WaitAsync(ct);
        try
        {
            var user = await _userManager.FindByNameAsync(shopper)
                ?? throw new DebtApiException(401, "The signed-in shopper no longer exists.");
            var claims = await _userManager.GetClaimsAsync(user);
            var existing = claims.FirstOrDefault(c => c.Type == CLAIM_TYPE);
            if (existing is not null)
            {
                if (existing.Value == spinwheelUserId) return; // a repeat is a success
                throw new DebtApiException(409, "This shopper is already linked to a different Spinwheel user.");
            }

            var others = await _userManager.GetUsersForClaimAsync(new Claim(CLAIM_TYPE, spinwheelUserId));
            if (others.Any(u => u.Id != user.Id))
                throw new DebtApiException(409, "This Spinwheel user is already linked to another shopper.");

            var result = await _userManager.AddClaimAsync(user, new Claim(CLAIM_TYPE, spinwheelUserId));
            if (!result.Succeeded)
                throw new DebtApiException(500, "The link could not be saved.");
        }
        finally
        {
            LinkGate.Release();
        }
    }
}
