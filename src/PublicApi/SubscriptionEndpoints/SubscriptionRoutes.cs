using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscriptionServices(ISubscriptionBilling Billing, UserManager<ApplicationUser> Users);

internal static class SubscriptionRoutes
{
    internal static RouteHandlerBuilder WithSubscriptionDefaults(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .AddEndpointFilter<BillingErrorFilter>();
}

internal sealed class BillingErrorFilter : IEndpointFilter
{
    private readonly ILogger<BillingErrorFilter> _logger;

    public BillingErrorFilter(ILogger<BillingErrorFilter> logger)
    {
        _logger = logger;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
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
                BillingError.PlanUnavailable => (400, "Select an available product handle from the subscription plans."),
                BillingError.Rejected => (422, "Billing declined the enrollment. Check your account and plan."),
                BillingError.Unavailable => (503, "Subscription billing is unavailable."),
                BillingError.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                _ => (502, "Unexpected response from subscription billing.")
            };
            if (status >= 500)
            {
                _logger.LogWarning("Subscription billing failed with {BillingError}", ex.Error);
            }
            return Results.Problem(statusCode: status, title: title);
        }
    }
}
