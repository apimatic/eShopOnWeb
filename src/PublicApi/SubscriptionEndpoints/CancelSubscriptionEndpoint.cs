using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; }
}

/// <summary>
/// Cancels one of the caller's subscriptions immediately. Cancelling an already-canceled subscription
/// succeeds and returns its current state.
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, SubscriptionCallContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, [AsParameters] SubscriptionCallContext context) =>
            {
                return await HandleAsync(new CancelSubscriptionRequest(subscriptionId), context);
            })
            .Produces<SubscriptionResponse>()
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, SubscriptionCallContext context)
    {
        var account = await context.AccountResolver.ResolveAsync(context.User);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await context.Billing.CancelAsync(account, request.SubscriptionId, context.CancellationToken);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(subscription) });
    }
}
