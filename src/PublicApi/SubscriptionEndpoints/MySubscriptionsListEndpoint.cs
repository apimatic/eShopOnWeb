using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the authenticated shopper's subscriptions as held by Maxio.</summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, HttpContext context, ISubscriptionService service) =>
            {
                var identity = SubscriptionEndpointHelpers.TryGetIdentity(user);
                if (identity is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionsRequest(identity, context.RequestAborted), service);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List my subscriptions",
                Description = "Lists subscriptions belonging to the authenticated shopper in Maxio.",
                OperationId = "subscriptions.listMine",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service)
    {
        var subscriptions = await service.GetMySubscriptionsAsync(request.Identity!, request.CancellationToken);
        var response = new MySubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = subscriptions.ToList()
        };

        return Results.Ok(response);
    }
}

public class MySubscriptionsRequest : BaseRequest
{
    public SubscriptionIdentity? Identity { get; init; }
    public CancellationToken CancellationToken { get; }

    public MySubscriptionsRequest()
    {
    }

    public MySubscriptionsRequest(SubscriptionIdentity identity, CancellationToken cancellationToken)
    {
        Identity = identity;
        CancellationToken = cancellationToken;
    }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public IList<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();
}
