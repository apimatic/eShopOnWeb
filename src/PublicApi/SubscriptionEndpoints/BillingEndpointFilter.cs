using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingRoutes
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter<BillingEndpointFilter>()
            .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
}

internal sealed class BillingEndpointFilter(ILogger<BillingEndpointFilter> log) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        // Reserve five seconds of the 30s budget for checking an uncertain write.
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        context.RequestAborted = deadline.Token;
        try
        {
            return await next(invocation);
        }
        catch (BillingPending)
        {
            return Results.Accepted("/api/my-subscriptions", new { status = "pending" });
        }
        catch (BillingProblem problem)
        {
            if (problem.Status >= 500)
                log.LogWarning("Invalid billing data for {Path} (trace {TraceId})",
                    context.Request.Path, context.TraceIdentifier);
            return Results.Problem(statusCode: problem.Status, title: problem.Message);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception error)
        {
            // The site's fallback exception middleware exposes exception messages. Keep provider
            // payloads, credentials and customer data out of both the response and logs.
            log.LogWarning("Billing request {Path} failed ({Failure}, provider status {Status}, trace {TraceId})",
                context.Request.Path, error.GetType().Name, (error as ApiException)?.StatusCode, context.TraceIdentifier);
            var (status, title) = error switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    (422, "Billing could not accept the customer details."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    (422, "Billing could not accept this subscription."),
                OperationCanceledException or SdkTimeoutException => (504, "Billing timed out."),
                SdkConnectionException or ApiException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } =>
                    (503, "Billing is temporarily unavailable."),
                SdkException => (502, "Billing could not process the request."),
                _ => (500, "The subscription request could not be completed.")
            };
            return Results.Problem(statusCode: status, title: title);
        }
        finally
        {
            context.RequestAborted = aborted;
        }
    }
}
