using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Enrolls the authenticated shopper in a Maxio plan. Safe to retry: the
/// customer and subscription references are deterministic, so a double-click
/// can never create duplicate billing records.
/// </summary>
public class SubscribeEndpoint
    : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(
        IHttpContextAccessor httpContextAccessor, ILogger<SubscribeEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<SubscribeResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request, ISubscriptionService subscriptionService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext?.User.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await CurrentUser.ResolveAsync(httpContext.User, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new
            {
                error = "planHandle is required. Use GET /api/subscription-plans to list available plans."
            });
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(user, request.PlanHandle, default);
            var response = new SubscribeResponse(request.CorrelationId())
            {
                Subscription = result.Subscription
            };

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (PlanRequiresPaymentMethodException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex,
                "Maxio failed while enrolling user {UserId} in plan {PlanHandle}. Response: {ResponseBody}",
                user.Id, request.PlanHandle, ex.ResponseBody);

            return Results.Json(
                new { error = "The billing provider could not complete the enrollment. Please try again later." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}