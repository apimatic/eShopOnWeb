using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingHttp
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder builder) => builder
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    public static async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        var services = context.RequestServices;
        var log = services.GetRequiredService<ILogger<SubscriptionService>>();
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var user = await services.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(context.User);
            if (user == null) return Results.Unauthorized();
            var result = await action(services.GetRequiredService<SubscriptionService>(), user, budget.Token);
            log.LogInformation("Billing {Operation} returned {Status}. Trace {TraceId}", context.Request.Path,
                (result as IStatusCodeHttpResult)?.StatusCode, context.TraceIdentifier);
            return result;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (BillingPending)
        {
            log.LogWarning("Billing confirmation pending. Trace {TraceId}", context.TraceIdentifier);
            return Results.Problem("Billing confirmation is pending. Check your subscriptions before retrying.", statusCode: 409);
        }
        // The application-wide handler exposes exception messages. Do not pass SDK, URL or DB details to it.
        catch (Exception ex)
        {
            var upstream = (int?)(ex as ApiException)?.StatusCode;
            log.LogError("Billing {Operation} failed ({Failure}, upstream {Status}). Trace {TraceId}",
                context.Request.Path, ex.GetType().Name, upstream, context.TraceIdentifier);
            var (status, detail) = ex switch
            {
                SdkTimeoutException or OperationCanceledException => (504, "Billing did not respond in time."),
                ApiException when upstream is 400 or 409 or 422 => (upstream.Value, "Billing rejected the subscription request."),
                ApiException when upstream == 429 => (503, "Billing is temporarily busy."),
                SdkConnectionException => (503, "Billing is temporarily unavailable."),
                SdkException or InvalidBillingResponse => (502, "Unable to verify billing information."),
                _ => (500, "Unable to process the billing request.")
            };
            return Results.Problem(detail, statusCode: status);
        }
    }
}
