using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the authenticated user's subscriptions
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, Subscriber, ISubscriptionService, CancellationToken>
{
    private readonly IMapper _mapper;

    public MySubscriptionListEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriberResolver resolver, ISubscriptionService subscriptions,
                CancellationToken cancellationToken) =>
            {
                var subscriber = await resolver.ResolveAsync(user);
                return subscriber == null
                    ? Results.Unauthorized()
                    : await HandleAsync(subscriber, subscriptions, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Subscriber subscriber, ISubscriptionService subscriptions,
        CancellationToken cancellationToken)
    {
        var response = new ListMySubscriptionsResponse();

        var items = await subscriptions.ListSubscriptionsAsync(subscriber, cancellationToken);

        response.Subscriptions.AddRange(items.Select(_mapper.Map<SubscriptionDto>));

        return Results.Ok(response);
    }
}
