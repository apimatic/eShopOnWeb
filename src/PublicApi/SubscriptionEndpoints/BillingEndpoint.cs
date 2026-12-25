using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingEndpoint
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints")
        .Produces(401)
        .AddEndpointFilter<BillingFilter>();

    public static Shopper Shopper(this HttpContext context) => (Shopper)context.Items[typeof(Shopper)]!;
}

internal sealed class BillingFilter(UserManager<ApplicationUser> users, ILogger<BillingFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            var user = await users.GetUserAsync(http.User);
            if (user == null || string.IsNullOrWhiteSpace(user.Email)) return Results.Unauthorized();
            http.Items[typeof(Shopper)] = new Shopper(user.Id, user.Email);
            return await next(context);
        }
        catch (BillingException ex)
        {
            var (code, title) = ex.Error switch
            {
                BillingError.InvalidPlan => (400, "Select an available product handle."),
                BillingError.Conflict => (409, "Billing account records conflict."),
                BillingError.Rejected => (422, "The billing request was declined."),
                BillingError.Unavailable => (503, "Billing is temporarily unavailable."),
                BillingError.Timeout => (504, "Billing request timed out."),
                _ => (502, "Invalid billing response.")
            };
            logger.LogWarning("Billing request {Trace} returned {Status}", http.TraceIdentifier, code);
            return Results.Problem(statusCode: code, title: title);
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
        {
            logger.LogError("Billing request {Trace} failed: {Failure}", http.TraceIdentifier, ex.GetType().Name);
            return Results.Problem(statusCode: 500, title: "Unable to process billing request.");
        }
    }
}
