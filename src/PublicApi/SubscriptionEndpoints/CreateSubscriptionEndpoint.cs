using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        ISubscriptionService subscriptions,
        CancellationToken cancellationToken)
    {
        var username = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var user = await userManager.FindByNameAsync(username);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken));
        }
        catch (SubscriptionFlowException exception)
        {
            return SubscriptionEndpointResponses.FromException(exception);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointResponses.FromException(exception);
        }
        catch (HttpRequestException exception)
        {
            return SubscriptionEndpointResponses.ServiceUnavailable(exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return SubscriptionEndpointResponses.ServiceUnavailable(exception);
        }
    }
}
