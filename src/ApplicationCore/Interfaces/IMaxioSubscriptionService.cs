using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlansResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);
    Task<SubscriptionDto> SubscribeAsync(string userReference, string? email, string planHandle, Guid correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(string userReference, Guid correlationId, CancellationToken cancellationToken);
}
