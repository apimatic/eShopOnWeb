using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionUsageRequest
{
    public SubscriptionUsageRequest(int subscriptionId, string? date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; }

    public string? Date { get; }
}

public sealed class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Memo { get; set; }
}

public sealed class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? Name { get; set; }
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public IReadOnlyList<UsageEntryDto> Usages { get; set; } = Array.Empty<UsageEntryDto>();
}

public sealed class UsageForDayResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public IReadOnlyList<UsageComponentDto> Components { get; set; } = Array.Empty<UsageComponentDto>();
}

/// <summary>
/// Returns the shopper's metered usage for one calendar day.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, SubscriptionUsageRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;

    public SubscriptionUsageEndpoint(MaxioAdvancedBillingClient client, MaxioBillingService billing)
    {
        _client = client;
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            async (int subscriptionId, string? date, CancellationToken cancellationToken) =>
                await HandleAsync(new SubscriptionUsageRequest(subscriptionId, date), cancellationToken))
            .Produces<UsageForDayResponse>()
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(SubscriptionUsageRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionUsageRequest request, CancellationToken cancellationToken)
    {
        if (!MaxioText.TryParseDay(request.Date, out var day))
        {
            return MaxioResults.Fail(400, "date is required in YYYY-MM-DD format.");
        }

        try
        {
            var shopper = await _billing.GetShopperAsync(cancellationToken);
            var customer = await _billing.ResolveCustomerAsync(shopper, cancellationToken);
            if (customer.Id is null
                || !await _billing.IsOwnedAsync(customer.Id.Value, request.SubscriptionId, cancellationToken))
            {
                return MaxioResults.Fail(404, "Subscription not found.");
            }

            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = request.SubscriptionId },
                cancellationToken: cancellationToken);

            var since = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
            var until = since.AddDays(1);

            var results = new List<UsageComponentDto>();
            var truncated = false;

            foreach (var item in components)
            {
                var component = item.Component;
                if (component?.Kind != ComponentKind.MeteredComponent || component.ComponentId is null)
                {
                    continue;
                }

                var (usages, wasTruncated) = await _billing.ListUsagesAsync(
                    request.SubscriptionId, component.ComponentId.Value, since, until, cancellationToken);
                truncated |= wasTruncated;

                var entries = usages
                    .Select(usage => new UsageEntryDto
                    {
                        Id = usage.Id,
                        Quantity = ReadQuantity(usage),
                        CreatedAt = usage.CreatedAt,
                        Memo = usage.Memo
                    })
                    .ToList();

                results.Add(new UsageComponentDto
                {
                    ComponentId = component.ComponentId,
                    Name = component.Name,
                    TotalQuantity = entries.Sum(entry => entry.Quantity),
                    Truncated = wasTruncated,
                    Usages = entries
                });
            }

            return Results.Ok(new UsageForDayResponse
            {
                SubscriptionId = request.SubscriptionId,
                Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TotalQuantity = results.Sum(component => component.TotalQuantity),
                Truncated = truncated,
                Components = results
            });
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }

    private static decimal ReadQuantity(Usage usage)
    {
        if (usage.Quantity is null)
        {
            return 0m;
        }

        if (usage.Quantity.TryGetInt(out var whole))
        {
            return whole;
        }

        if (usage.Quantity.TryGetString(out var text)
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }
}
