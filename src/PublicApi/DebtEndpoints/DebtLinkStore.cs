using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Keeps each shopper's Spinwheel user ID as a claim on their Identity user, so it lives in the identity
/// store and survives restarts wherever that store does. The caller is the JWT's <c>ClaimTypes.Name</c>.
/// </summary>
public class DebtLinkStore
{
    public const string CLAIM_TYPE = "spinwheel_user_id";

    private readonly UserManager<ApplicationUser> _users;

    public DebtLinkStore(UserManager<ApplicationUser> users) => _users = users;

    public async Task<string?> GetAsync(ClaimsPrincipal caller)
    {
        var user = await FindAsync(caller);
        if (user is null) return null;
        var claims = await _users.GetClaimsAsync(user);
        return claims.FirstOrDefault(c => c.Type == CLAIM_TYPE)?.Value;
    }

    /// <summary>Returns false when the caller's own user cannot be found.</summary>
    public async Task<bool> SetAsync(ClaimsPrincipal caller, string spinwheelUserId)
    {
        var user = await FindAsync(caller);
        if (user is null) return false;
        var claims = await _users.GetClaimsAsync(user);
        var existing = claims.Where(c => c.Type == CLAIM_TYPE).ToList();
        if (existing.Count == 1 && existing[0].Value == spinwheelUserId) return true;
        if (existing.Count == 1)
        {
            var result = await _users.ReplaceClaimAsync(user, existing[0], new Claim(CLAIM_TYPE, spinwheelUserId));
            return result.Succeeded;
        }
        if (existing.Count > 1) await _users.RemoveClaimsAsync(user, existing);
        return (await _users.AddClaimAsync(user, new Claim(CLAIM_TYPE, spinwheelUserId))).Succeeded;
    }

    private async Task<ApplicationUser?> FindAsync(ClaimsPrincipal caller)
    {
        var name = caller.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
    }
}
