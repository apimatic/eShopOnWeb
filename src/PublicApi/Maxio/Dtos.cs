using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(string Handle, string Name, string? Description, decimal Price, long PriceInCents, int? Interval, string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string State, string? PlanHandle, string? PlanName, decimal? Price, long? PriceInCents,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt, DateTimeOffset? CurrentPeriodEndsAt);

public record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool Truncated);

/// <summary>The authenticated shopper, resolved from the validated JWT principal.</summary>
public record Shopper(string Id, string UserName, string Email);
