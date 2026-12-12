using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionEnrollmentStore
{
    /// <summary>
    /// Inserts the claim row. Returns <c>false</c> when the store refuses it because a row with the same
    /// user key already exists (the primary-key refusal is the duplicate guard).
    /// </summary>
    Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);

    Task<SubscriptionEnrollment?> GetAsync(string userKey, CancellationToken cancellationToken);

    Task SaveAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);

    /// <summary>Deletes the claim row so the shopper can try again. A row already gone is not an error.</summary>
    Task ReleaseAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);
}
