using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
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

/// <summary>
/// Returns the signed-in shopper's metered usage for one day.
/// </summary>
public class SubscriptionUsageEndpoint : IEndpoint<IResult, UsageRequest>
{
    private const int UsagePerPage = 200;
    private const int MaxUsagePages = 50;

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionUsageEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, string? date) =>
                {
                    return await HandleAsync(new UsageRequest(subscriptionId, date));
                })
            .Produces<UsageResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(UsageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Date)
            || !DateOnly.TryParseExact(
                request.Date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var day))
        {
            return MaxioResults.BadRequest("The date query parameter is required in YYYY-MM-DD format.");
        }

        var context = _httpContextAccessor.HttpContext;
        var userName = MaxioHelpers.RequireUserName(context!);
        var cancellationToken = MaxioHelpers.GetCancellationToken(context);

        try
        {
            await MaxioHelpers.ReadOwnedSubscriptionAsync(
                _client, request.SubscriptionId, userName, cancellationToken);

            var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = since.AddDays(1);

            var components = await MaxioCall.ExecuteAsync(() =>
                _client.SubscriptionComponents.ListSubscriptionComponents(
                    new ListSubscriptionComponentsRequest { SubscriptionId = request.SubscriptionId },
                    cancellationToken: cancellationToken));

            var meteredComponents = components
                .Select(response => response.Component)
                .Where(component => component is not null
                    && component.Kind == ComponentKind.MeteredComponent
                    && component.ComponentId is not null)
                .Select(component => component!)
                .ToList();

            var result = new UsageResponse
            {
                SubscriptionId = request.SubscriptionId,
                Date = request.Date!,
                Components = new List<UsageComponentDto>()
            };

            var componentResults = new List<UsageComponentDto>();
            var total = 0m;
            var truncated = false;

            foreach (var component in meteredComponents)
            {
                var componentId = component.ComponentId!.Value;
                var (quantity, overage, componentTruncated) = await SumUsageAsync(
                    request.SubscriptionId, componentId, since, until, cancellationToken);

                truncated |= componentTruncated;
                total += quantity;

                componentResults.Add(new UsageComponentDto
                {
                    ComponentId = componentId,
                    Name = component.Name,
                    Quantity = quantity,
                    OverageQuantity = overage
                });
            }

            result.Components = componentResults;
            result.TotalQuantity = total;
            result.Truncated = truncated;

            return Results.Ok(result);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }

    private async Task<(decimal Quantity, int OverageQuantity, bool Truncated)> SumUsageAsync(
        int subscriptionId,
        int componentId,
        DateTimeOffset since,
        DateTimeOffset until,
        System.Threading.CancellationToken cancellationToken)
    {
        var total = 0m;
        var overage = 0;
        var page = 1;
        var truncated = false;

        while (true)
        {
            var usages = await MaxioCall.ExecuteAsync(() =>
                _client.SubscriptionComponents.ListUsages(
                    new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(subscriptionId),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = UsagePerPage
                    },
                    cancellationToken: cancellationToken));

            if (usages.Count == 0)
            {
                break;
            }

            foreach (var usageResponse in usages)
            {
                total += MaxioHelpers.ParseQuantity(usageResponse.Usage.Quantity);
                overage += usageResponse.Usage.OverageQuantity ?? 0;
            }

            if (usages.Count < UsagePerPage)
            {
                break;
            }

            if (page >= MaxUsagePages)
            {
                truncated = true;
                break;
            }

            page++;
        }

        return (total, overage, truncated);
    }
}
