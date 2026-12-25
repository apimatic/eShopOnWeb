using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlanDto[]>(StatusCodes.Status200OK)
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> HandleAsync(ISubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await subscriptions.ListPlansAsync(cancellationToken));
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
