using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MySubscriptionListEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (IMaxioSubscriptionService service) => await HandleAsync(service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(200)
            .Produces(401)
            .Produces(502)
            .Produces(503)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioSubscriptionService service)
    {
        var principal = _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal();
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(principal, cancellationToken));
        }
        catch (SubscriptionIdentityException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Subscriptions are temporarily unavailable.", statusCode: 502);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("Subscriptions are temporarily unavailable.", statusCode: 503);
        }
    }
}
