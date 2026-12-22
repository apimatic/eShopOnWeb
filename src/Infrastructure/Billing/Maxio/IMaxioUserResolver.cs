using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Resolves the authenticated caller (from a JWT-authenticated
/// <see cref="ClaimsPrincipal"/>) into the eShopOnWeb user profile used for
/// Maxio customer provisioning.
/// </summary>
public interface IMaxioUserResolver
{
    /// <summary>
    /// Resolves the caller's eShopOnWeb user, or null when the principal is not
    /// authenticated or no matching user exists.
    /// </summary>
    Task<MaxioUserProfile?> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default);
}