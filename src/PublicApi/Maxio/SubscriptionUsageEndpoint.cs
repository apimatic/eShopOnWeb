using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionUsageEndpoint : IEndpoint<IResult, UsageRequest>
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private readonly MaxioApiService _api;
    private readonly MaxioCustomerService _customers;
    private readonly IHttpContextAccessor _http;

    public SubscriptionUsageEndpoint(
        MaxioApiService api,
        MaxioCustomerService customers,
        IHttpContextAccessor http)
    {
        _api = api;
        _customers = customers;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date) =>
                    await HandleAsync(new UsageRequest { SubscriptionId = subscriptionId, Date = date }))
            .Produces<SubscriptionUsageResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UsageRequest request)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;
        var username = _http.HttpContext?.User?.Identity?.Name;

        if (string.IsNullOrWhiteSpace(username))
        {
            return MaxioResults.Error(StatusCodes.Status401Unauthorized, "A signed-in shopper is required.");
        }

        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return MaxioResults.Error(
                StatusCodes.Status422UnprocessableEntity,
                "A usage date in YYYY-MM-DD format is required.");
        }

        try
        {
            var customerId = await _customers.GetOrCreateCustomerIdAsync(username, ct);
            var owned = await _api.GetOwnedSubscriptionAsync(customerId, request.SubscriptionId, ct);
            if (owned is null)
            {
                return MaxioResults.Error(StatusCodes.Status404NotFound, "Subscription not found for this shopper.");
            }

            var components = await _api.CallAsync(
                token => _api.Client.SubscriptionComponents.ListSubscriptionComponents(
                    new ListSubscriptionComponentsRequest { SubscriptionId = request.SubscriptionId },
                    cancellationToken: token),
                ct);

            var meteredComponents = components
                .Select(response => response.Component)
                .Where(component => component is not null && component.Kind == ComponentKind.MeteredComponent)
                .Select(component => component!)
                .ToList();

            var responseDto = new SubscriptionUsageResponse
            {
                SubscriptionId = request.SubscriptionId,
                Date = date
            };

            var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            foreach (var component in meteredComponents)
            {
                if (component.ComponentId is null)
                {
                    continue;
                }

                var componentId = component.ComponentId.Value;
                var componentQuantity = 0m;
                var truncated = false;

                for (var page = 1; page <= MaxPages; page++)
                {
                    var usages = await _api.CallAsync(
                        token => _api.Client.SubscriptionComponents.ListUsages(
                            new ListUsagesRequest
                            {
                                SubscriptionIdOrReference = SubscriptionIdOrReference.Int(request.SubscriptionId),
                                ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                                SinceDate = since,
                                UntilDate = until,
                                Page = page,
                                PerPage = PageSize
                            },
                            cancellationToken: token),
                        ct);

                    componentQuantity += usages.Sum(usage => ReadQuantity(usage.Usage));

                    if (usages.Count < PageSize)
                    {
                        break;
                    }

                    if (page == MaxPages)
                    {
                        truncated = true;
                    }
                }

                responseDto.Components.Add(new SubscriptionUsageComponentDto
                {
                    ComponentId = componentId,
                    Name = component.Name,
                    UnitName = component.UnitName,
                    Quantity = componentQuantity
                });

                responseDto.TotalQuantity += componentQuantity;
                responseDto.Truncated |= truncated;
            }

            return Results.Ok(responseDto);
        }
        catch (Exception ex)
        {
            return MaxioResults.FromException(ex);
        }
    }

    private static decimal ReadQuantity(Usage usage)
    {
        if (usage.Quantity is null)
        {
            return 0m;
        }

        if (usage.Quantity.TryGetInt(out var integer))
        {
            return integer;
        }

        if (usage.Quantity.TryGetString(out var text)
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }
}
