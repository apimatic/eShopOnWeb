using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRoutes
{
    public static RouteHandlerBuilder AsSubscriptionEndpoint(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (BillingException ex)
                {
                    var (status, title) = ex.Error switch
                    {
                        BillingError.UnknownPlan => (400, "Select an available subscription plan."),
                        BillingError.Rejected => (422, "Billing could not accept this enrollment."),
                        BillingError.Unavailable => (503, "Billing is temporarily unavailable."),
                        BillingError.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                        _ => (502, "Unexpected response from billing.")
                    };
                    return Results.Problem(statusCode: status, title: title);
                }
            });

    public static async Task<ApplicationUser?> GetShopperAsync(this HttpContext context)
    {
        var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var id = users.GetUserId(context.User);
        if (id != null) return await users.FindByIdAsync(id);

        // Tokens issued before the ID claim was added contain only the login name.
        var name = context.User.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : await users.FindByNameAsync(name);
    }
}
