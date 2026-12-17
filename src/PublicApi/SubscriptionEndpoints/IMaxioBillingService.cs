using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioBillingService
{
    Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(string userId, string email, string userName, string productHandle, Guid correlationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string userId, Guid correlationId, CancellationToken cancellationToken);
}
