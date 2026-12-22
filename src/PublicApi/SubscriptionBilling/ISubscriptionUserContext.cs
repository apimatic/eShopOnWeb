using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// The authenticated app user behind the JWT caller, resolved for Maxio billing calls.
/// The caller's identity comes from the access token; the subscription flows never accept a
/// caller-supplied user id.
/// </summary>
public interface ISubscriptionUserContext
{
    /// <summary>
    /// Resolves the Identity user behind the current JWT. Throws a
    /// <see cref="SubscriptionBillingException"/> with status 401 when the token does not map to
    /// a resolvable account.
    /// </summary>
    Task<SubscriptionUser> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The resolved caller as the Maxio billing flows use it. The user id doubles as the Maxio
/// customer reference (the provider-side business key, unique per customer).
/// </summary>
public sealed record SubscriptionUser(
    string UserId,
    string UserName,
    string Email,
    string FirstName,
    string LastName);