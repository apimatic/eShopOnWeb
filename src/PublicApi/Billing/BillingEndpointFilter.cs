using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingEndpointFilter(ILogger<BillingEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (BillingException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
        catch (SdkException exception)
        {
            LogProviderFailure(logger, exception);
            return exception switch
            {
                SdkTimeoutException => Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout,
                    title: "The billing provider timed out."),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "The billing provider is temporarily unavailable."),
                _ => Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                    title: "The billing provider could not complete the request.")
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError("Subscription billing failed ({FailureType}, trace ID {TraceId}).",
                exception.GetType().Name, context.HttpContext.TraceIdentifier);
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
                title: "Subscription billing could not complete the request.");
        }
    }

    internal static void LogProviderFailure(ILogger logger, Exception exception)
    {
        var response = exception as ApiException;
        var requestId = response?.Headers.TryGetValues("X-Request-Id", out var values) == true
            ? values.FirstOrDefault()
            : null;
        logger.LogWarning("Maxio billing operation failed ({FailureType}, HTTP {ProviderStatus}, request ID {ProviderRequestId}).",
            exception.GetType().Name, (int?)response?.StatusCode, requestId);
    }

    internal static RouteHandlerBuilder Configure(RouteHandlerBuilder route)
    {
        route.WithRequestTimeout(TimeSpan.FromSeconds(25));
        return route
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter<BillingEndpointFilter>()
            .WithTags("Subscription Billing")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);
    }
}
