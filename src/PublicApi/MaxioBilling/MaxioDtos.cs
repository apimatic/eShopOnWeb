using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed record PlanInfo(
    int ProductId,
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit,
    int BrandId,
    string BrandName);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated);

public sealed record UsageLine(int? ComponentId, string? ComponentHandle, string? ComponentName, decimal Quantity);

public sealed record UsageSummary(
    DateOnly Date,
    decimal TotalQuantity,
    IReadOnlyList<UsageLine> Components,
    bool Truncated);
