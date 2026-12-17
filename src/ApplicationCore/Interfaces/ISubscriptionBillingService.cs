using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken = default);

    Task<SubscribeOutcome> SubscribeAsync(
        string userIdentity,
        string email,
        string? productHandle,
        Guid correlationId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionSummaryDto>> GetMySubscriptionsAsync(
        string userIdentity,
        Guid correlationId,
        CancellationToken cancellationToken = default);
}
