using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan: ensures a Maxio customer exists for the
/// eShopOnWeb user (idempotently), enrolls them in the plan, and confirms plan, price,
/// state and next billing date. A double-click never creates two customers or two
/// subscriptions — the second claim is refused by the app's own store before Maxio is called.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest request, MaxioSubscriptionService service) =>
            {
                return await HandleAsync(request, service);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, MaxioSubscriptionService service)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null || UserIdentity.GetUserName(httpContext.User) is not { } userName)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await service.CreateSubscriptionAsync(userName, request.PlanHandle ?? string.Empty, httpContext.RequestAborted);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = subscription
            };

            return Results.Created($"api/my-subscriptions/{subscription.SubscriptionId}", response);
        }
        catch (MaxioBillingException ex)
        {
            return MaxioBillingErrorResults.Map(ex);
        }
    }
}