using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingFilter(ILogger<BillingFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        context.RequestAborted = deadline.Token;
        try
        {
            return await next(invocation);
        }
        catch (Exception e) when (!aborted.IsCancellationRequested)
        {
            logger.LogWarning("Billing request {Trace} failed with {Kind} and provider status {Status}",
                context.TraceIdentifier, e.GetType().Name, (int?)(e as ApiException)?.StatusCode);
            var (status, title) = e switch
            {
                BillingPendingException => (409, "Enrollment is pending confirmation. Check your subscriptions."),
                SdkTimeoutException or OperationCanceledException => (504, "Billing request timed out."),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => (422, "Billing rejected this enrollment."),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }
                    or SdkConnectionException => (503, "Billing is temporarily unavailable."),
                SdkException or InvalidBillingResponseException => (502, "Billing returned an unexpected response."),
                _ => (500, "The billing request could not be completed.")
            };
            return Results.Problem(statusCode: status, title: title);
        }
        finally
        {
            context.RequestAborted = aborted;
        }
    }
}
