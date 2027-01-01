using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionEndpointFilter(ILogger<SubscriptionEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var response = context.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException error)
        {
            logger.LogWarning("Maxio operation {Operation} returned status {StatusCode}.", error.Operation, (int)error.Status);

            if (error.Status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.RetryAfter = error.RetryAfter ?? "120";
            }

            return error.Status switch
            {
                HttpStatusCode.UnprocessableEntity when HttpMethods.IsPost(context.HttpContext.Request.Method)
                    => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Billing could not accept the enrollment."),
                HttpStatusCode.GatewayTimeout
                    => Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "Billing did not respond in time."),
                HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Billing is temporarily unavailable."),
                _ => Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Billing could not complete the request.")
            };
        }
    }
}
