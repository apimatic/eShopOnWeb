using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRoutes
{
    internal static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AddEndpointFilter(HandleErrorsAsync);

    internal static Task<ApplicationUser?> GetShopperAsync(this HttpContext context)
    {
        var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        return users.GetUserAsync(context.User);
    }

    private static async ValueTask<object?> HandleErrorsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (BillingException ex)
        {
            var (status, title) = ex.Failure switch
            {
                BillingFailure.PlanNotFound => (404, "This plan is not available."),
                BillingFailure.Rejected => (422, "Billing declined the enrollment. Check your account and plan."),
                BillingFailure.Pending => (409, "Enrollment is unconfirmed. Check your subscriptions before retrying."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                _ => (502, "The billing service returned an unexpected response.")
            };
            return Results.Problem(statusCode: status, title: title);
        }
        catch (Exception ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The legacy exception middleware returns exception messages to callers.
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>();
            logger.LogError("Unexpected billing error of type {ErrorType}", ex.GetType().Name);
            return Results.Problem(statusCode: 500, title: "Could not complete the billing request.");
        }
    }
}
