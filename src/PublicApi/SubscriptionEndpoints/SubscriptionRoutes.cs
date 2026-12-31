using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRoutes
{
    internal static RouteHandlerBuilder WithSubscriptionDefaults(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .AddEndpointFilter(HandleBillingErrors);

    internal static async Task<ApplicationUser?> GetShopperAsync(this HttpContext context)
    {
        var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (id != null)
        {
            return await users.FindByIdAsync(id);
        }

        // Previously issued PublicApi tokens only carry the username.
        var name = context.User.Identity?.Name;
        return name == null ? null : await users.FindByNameAsync(name);
    }

    private static async ValueTask<object?> HandleBillingErrors(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(invocation);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex) when (ex is MaxioConfigurationException or MaxioException or
                                   HttpRequestException or JsonException or OperationCanceledException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>();
            logger.LogWarning("Subscription billing failed ({Reason}, upstream status {Status})",
                ex.GetType().Name, (ex as MaxioException)?.Status);

            return ex switch
            {
                MaxioException { IsConflict: true } => Results.Problem(statusCode: 422,
                    title: "Billing could not accept this enrollment."),
                MaxioConfigurationException or MaxioException { Status: HttpStatusCode.TooManyRequests }
                    => Results.Problem(statusCode: 503, title: "Subscription billing is unavailable."),
                OperationCanceledException => Results.Problem(statusCode: 504,
                    title: "Billing timed out. Check your subscriptions before retrying."),
                _ => Results.Problem(statusCode: 502, title: "Could not confirm the billing result.")
            };
        }
    }
}
