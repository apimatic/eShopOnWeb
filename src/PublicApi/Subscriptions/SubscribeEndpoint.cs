using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeRequest request, IMaxioSubscriptionService service) =>
                await HandleAsync(request, service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionResponse>(200)
            .Produces(401)
            .Produces(404)
            .Produces(409)
            .Produces(502)
            .Produces(503)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService service)
    {
        try
        {
            var subscription = await service.SubscribeAsync(
                _httpContextAccessor.HttpContext?.User ?? new System.Security.Claims.ClaimsPrincipal(),
                request.PlanHandle,
                _httpContextAccessor.HttpContext?.RequestAborted ?? default);
            return Results.Ok(subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { message = "The requested subscription plan is not available." });
        }
        catch (SubscriptionEnrollmentInProgressException)
        {
            return Results.Conflict(new { message = "A subscription request for this plan is already processing." });
        }
        catch (SubscriptionVerificationException)
        {
            return Results.Problem("The subscription could not be verified with Maxio. Retry shortly.", statusCode: 503);
        }
        catch (SubscriptionIdentityException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Maxio could not complete the subscription request.", statusCode: 502);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("Maxio is temporarily unavailable.", statusCode: 503);
        }
    }
}

public sealed class SubscribeRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}
