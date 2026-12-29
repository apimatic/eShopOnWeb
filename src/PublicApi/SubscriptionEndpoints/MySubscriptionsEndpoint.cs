using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class UserSubscriptionRequest : BaseRequest
{
    public ClaimsPrincipal User { get; init; } = new();
    public CancellationToken CancellationToken { get; init; }
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>Lists the caller's own subscriptions in the configured product family.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, UserSubscriptionRequest, ISubscriptionService, SubscriberResolver>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, SubscriberResolver resolver, CancellationToken ct) =>
                await HandleAsync(new UserSubscriptionRequest { User = user, CancellationToken = ct }, service, resolver))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UserSubscriptionRequest request, ISubscriptionService service, SubscriberResolver resolver)
    {
        try
        {
            var who = await resolver.ResolveAsync(request.User);
            var subs = await service.ListSubscriptionsAsync(who, request.CancellationToken);
            return Results.Ok(new ListMySubscriptionsResponse(request.CorrelationId()) { Subscriptions = new List<SubscriptionDto>(subs) });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.Problem(ex);
        }
    }
}
