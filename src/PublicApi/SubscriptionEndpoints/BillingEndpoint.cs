using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingEndpoint
{
    internal static RouteHandlerBuilder AsBillingEndpoint(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints").Produces(401)
            .ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    internal static async Task<IResult> RunAsync(HttpContext context,
        Func<ApplicationUser, SubscriptionService, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        var services = context.RequestServices;
        try
        {
            var name = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(name))
                return Results.Unauthorized();

            var user = await services.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(name);
            if (user == null)
                return Results.Unauthorized();

            return await action(user, services.GetRequiredService<SubscriptionService>(), deadline.Token);
        }
        catch (BillingPendingException)
        {
            return Results.Problem("Billing confirmation is pending. Check your subscriptions before retrying.",
                statusCode: 409);
        }
        catch (Exception ex)
        {
            var logger = services.GetRequiredService<ILogger<SubscriptionService>>();
            var level = ex is SdkException or InvalidBillingResponseException or OperationCanceledException
                ? LogLevel.Warning : LogLevel.Error;
            logger.Log(level, "Billing request {TraceId} failed ({Category}, {ProviderStatus})",
                context.TraceIdentifier, ex.GetType().Name, (ex as ApiException)?.StatusCode);

            return ex switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    Results.Problem("Billing could not accept your account details.", statusCode: 422),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    Results.Problem("Billing could not accept this enrollment.", statusCode: 422),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    Results.Problem("Billing rejected the request.", statusCode: 422),
                ApiException { StatusCode: HttpStatusCode.Conflict } =>
                    Results.Problem("This enrollment conflicts with an existing record.", statusCode: 409),
                OperationCanceledException or SdkTimeoutException =>
                    Results.Problem("Billing did not respond in time.", statusCode: 504),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests
                    or HttpStatusCode.ServiceUnavailable } =>
                    Results.Problem("Billing is temporarily unavailable.", statusCode: 503),
                SdkException or InvalidBillingResponseException =>
                    Results.Problem("Unable to confirm the billing response.", statusCode: 502),
                _ => Results.Problem("Unable to complete the billing request.", statusCode: 500)
            };
        }
    }
}
