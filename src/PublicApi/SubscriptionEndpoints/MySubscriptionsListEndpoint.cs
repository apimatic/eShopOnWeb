using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public record ListMySubscriptionsQuery(ClaimsPrincipal User, CancellationToken RequestAborted);

/// <summary>
/// Lists the authenticated shopper's subscriptions, read live from Maxio (the system of record).
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ListMySubscriptionsQuery, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionBillingService billing, CancellationToken requestAborted) =>
            {
                return await HandleAsync(new ListMySubscriptionsQuery(user, requestAborted), billing);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .Produces<ErrorDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsQuery query, ISubscriptionBillingService billing)
    {
        var userName = query.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        try
        {
            var subscriptions = await billing.GetSubscriptionsAsync(userName, query.RequestAborted);
            return Results.Ok(new ListMySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionDto.From).ToList(),
            });
        }
        catch (BillingException ex)
        {
            return BillingResults.From(ex);
        }
    }
}
