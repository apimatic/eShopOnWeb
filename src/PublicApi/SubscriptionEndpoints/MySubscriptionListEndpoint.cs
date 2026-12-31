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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the logged-in shopper's subscriptions, ended ones included
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListEndpoint.Query, ISubscriptionService>
{
    public record Query(ClaimsPrincipal User, CancellationToken CancellationToken);

    private readonly IMapper _mapper;

    public MySubscriptionListEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new Query(user, cancellationToken), subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Query query, ISubscriptionService subscriptionService)
    {
        var (user, cancellationToken) = query;
        if (string.IsNullOrWhiteSpace(user.Identity?.Name))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await subscriptionService.ListSubscriptionsAsync(user.Identity.Name, cancellationToken);

        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(subscriptions.OrderByDescending(s => s.Id).Select(_mapper.Map<SubscriptionDto>));

        return Results.Ok(response);
    }
}
