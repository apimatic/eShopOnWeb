using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingRoute
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
            .AddEndpointFilter(HandleAsync);

    private static async ValueTask<object?> HandleAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        budget.CancelAfter(TimeSpan.FromSeconds(22));
        context.RequestAborted = budget.Token;
        try
        {
            return await next(invocation);
        }
        catch (Exception ex)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionService>>();
            logger.LogWarning("Billing request {TraceId} ended with {Failure} (provider status {Status})",
                context.TraceIdentifier, ex.GetType().Name, (int?)(ex as ApiException)?.StatusCode);

            return ex switch
            {
                BillingPendingException => Results.Problem(statusCode: 409,
                    title: "Enrollment is awaiting confirmation. Check your subscriptions before trying again."),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => Results.Problem(
                    statusCode: 422, title: "Billing could not accept this enrollment."),
                SdkTimeoutException or OperationCanceledException =>
                    Results.Problem(statusCode: 504, title: "Billing request timed out."),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests } =>
                    Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                SdkException or InvalidBillingResponseException =>
                    Results.Problem(statusCode: 502, title: "Unable to confirm billing information."),
                _ => Results.Problem(statusCode: 500, title: "Could not process this billing request.")
            };
        }
        finally
        {
            context.RequestAborted = aborted;
        }
    }
}
