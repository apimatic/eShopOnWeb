using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingEndpointExtensions
{
    public static RouteHandlerBuilder WithBillingDefaults(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces(401)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .ProducesProblem(504)
            .AddEndpointFilter<BillingFilter>();
}

internal sealed class BillingFilter(ILogger<BillingFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception e) when (e is MaxioException or HttpRequestException or JsonException or OperationCanceledException)
        {
            var status = (e as MaxioException)?.Status;
            logger.LogWarning("Billing failed with {FailureType} and upstream status {Status} for request {RequestId}",
                e.GetType().Name, status, http.TraceIdentifier);

            return status switch
            {
                HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict =>
                    Results.Problem(statusCode: 422, title: "The billing provider declined the enrollment."),
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                _ when e is OperationCanceledException =>
                    Results.Problem(statusCode: 504, title: "The billing request timed out. Check your subscriptions before retrying."),
                _ => Results.Problem(statusCode: 502, title: "Unable to confirm billing information.")
            };
        }
    }
}
