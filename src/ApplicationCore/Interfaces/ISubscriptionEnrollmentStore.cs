using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Persistence for <see cref="SubscriptionEnrollment"/> claims.</summary>
public interface ISubscriptionEnrollmentStore
{
    /// <summary>
    /// Inserts the claim. Returns false — without throwing — when the store refuses it because a claim for the same
    /// user already exists (primary-key violation). This insert is the duplicate guard: it runs before any billing write.
    /// </summary>
    Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);

    Task<SubscriptionEnrollment?> GetAsync(string userKey, CancellationToken cancellationToken);

    Task UpdateAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);

    /// <summary>Deletes the claim so the user can enroll again. A claim that is already gone is not an error.</summary>
    Task ReleaseAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken);
}
