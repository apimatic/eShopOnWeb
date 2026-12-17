using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscriptionCreationResult> SubscribeAsync(string userIdentity, string productHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionDetails>> GetUserSubscriptionsAsync(string userIdentity, CancellationToken cancellationToken = default);
}
