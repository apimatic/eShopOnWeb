using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointExtensions
{
    public static RouteHandlerBuilder WithSubscriptionBilling(this RouteHandlerBuilder route)
    {
        var policy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClaim(ClaimTypes.NameIdentifier)
            .Build();

        return route.RequireAuthorization(policy)
            .WithTags("SubscriptionEndpoints")
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AddEndpointFilter(HandleMaxioErrorsAsync);
    }

    private static async ValueTask<object?> HandleMaxioErrorsAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioRequestException exception)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<MaxioClient>>();
            logger.LogWarning("Maxio billing request failed. Upstream status: {StatusCode}. Configuration error: {ConfigurationError}.",
                exception.StatusCode, exception.ConfigurationError);

            if (exception.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Maxio rejected the enrollment.");
            }

            if (exception.ConfigurationError || exception.IsTransient || exception.StatusCode == HttpStatusCode.Conflict)
            {
                if (exception.StatusCode == HttpStatusCode.Conflict)
                {
                    context.HttpContext.Response.Headers.RetryAfter = "1";
                }

                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Subscription billing is temporarily unavailable.");
            }

            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription billing could not complete the request.");
        }
    }
}
