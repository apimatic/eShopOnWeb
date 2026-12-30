using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListMySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>True when the caller has more subscriptions than the page cap and this list is incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// Lists the caller's subscriptions (all states) to plans of the configured product family.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, SubscriptionCallContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([AsParameters] SubscriptionCallContext context) =>
            {
                return await HandleAsync(context);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionCallContext context)
    {
        var account = await context.AccountResolver.ResolveAsync(context.User);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        var list = await context.Billing.ListSubscriptionsAsync(account, context.CancellationToken);
        var response = new ListMySubscriptionsResponse
        {
            Truncated = list.Truncated,
        };
        response.Subscriptions.AddRange(list.Subscriptions.Select(SubscriptionDto.From));
        return Results.Ok(response);
    }
}
