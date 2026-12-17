using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionRepository
{
    Task UpsertAsync(SubscriptionRecord record, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionRecord>> ListForUserAsync(string userIdentity, CancellationToken cancellationToken = default);
}
