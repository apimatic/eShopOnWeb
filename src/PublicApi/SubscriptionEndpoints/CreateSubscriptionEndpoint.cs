using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the logged-in shopper to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpoint.Command, ISubscriptionService>
{
    /// <summary>The request body together with the identity from the caller's token.</summary>
    public record Command(CreateSubscriptionRequest Request, ClaimsPrincipal User, CancellationToken CancellationToken);

    private const string MySubscriptionsUri = "api/my-subscriptions";

    private readonly IMapper _mapper;

    public CreateSubscriptionEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new Command(request, user, cancellationToken), subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Command command, ISubscriptionService subscriptionService)
    {
        var (request, user, cancellationToken) = command;
        if (string.IsNullOrWhiteSpace(user.Identity?.Name))
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(user.Identity.Name, request.PlanHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Status = result.Status.ToString().ToLowerInvariant(),
            Plan = _mapper.Map<SubscriptionPlanDto>(result.Plan),
            Subscription = _mapper.Map<SubscriptionDto?>(result.Subscription)
        };

        return result.Status switch
        {
            SubscribeStatus.Created => Results.Created(MySubscriptionsUri, response),
            SubscribeStatus.Existing => Results.Ok(response),
            _ => Results.Accepted(MySubscriptionsUri, response)
        };
    }
}
