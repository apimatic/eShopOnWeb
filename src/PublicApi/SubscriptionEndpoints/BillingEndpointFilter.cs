using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingRoutes
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints")
        .ProducesProblem(400).Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
        .AddEndpointFilter<BillingEndpointFilter>();
}

internal sealed class BillingEndpointFilter(ILogger<BillingEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var aborted = http.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        http.RequestAborted = deadline.Token;
        try
        {
            return await next(context);
        }
        catch (Exception ex)
        {
            var status = (int?)(ex as ApiException)?.StatusCode;
            var (code, title) = ex switch
            {
                BillingException error => (error.Status, error.Message),
                OperationCanceledException when aborted.IsCancellationRequested => (499, "Request canceled."),
                OperationCanceledException or SdkTimeoutException => (504, "Billing timed out."),
                SdkConnectionException => (503, "Billing is temporarily unavailable."),
                ApiException when status == 429 => (503, "Billing is temporarily busy."),
                ApiException when status is 400 or 422 => (422, "Billing declined the enrollment details."),
                ApiException when status == 409 => (409, "Billing reported a conflict."),
                SdkException => (502, "Billing could not process the request."),
                _ => (500, "Unable to complete the billing request.")
            };
            logger.Log(code == 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing {Path} trace {TraceId} returned {Code}, provider {Status}, type {Failure}",
                http.Request.Path, http.TraceIdentifier, code, status, ex.GetType().Name);
            return Results.Problem(statusCode: code, title: title);
        }
        finally
        {
            http.RequestAborted = aborted;
        }
    }
}
