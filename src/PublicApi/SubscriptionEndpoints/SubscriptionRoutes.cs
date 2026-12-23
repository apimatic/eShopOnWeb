using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRoutes
{
    public static AuthorizeAttribute RequireBearer() => new()
    {
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
    };

    public static async Task<IResult> ExecuteAsync(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var billing = context.RequestServices.GetService<SubscriptionBilling>();
        if (billing is null)
        {
            return Results.Problem(statusCode: 503, title: "Subscription billing is unavailable.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            return await action(billing, user, budget.Token);
        }
        catch (BillingException ex)
        {
            if (ex.RetryAfter is int seconds)
            {
                context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return Results.Problem(statusCode: ex.StatusCode, title: ex.Message);
        }
        catch (SdkException ex)
        {
            var status = (ex as ApiException)?.StatusCode;
            LogFailure(context, ex, status);
            return (status, ex) switch
            {
                (HttpStatusCode.UnprocessableEntity, _) =>
                    Results.Problem(statusCode: 422, title: "Maxio could not accept this subscription request."),
                (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable, _) =>
                    Results.Problem(statusCode: 503, title: "Subscription billing is temporarily unavailable."),
                (_, SdkTimeoutException) => Results.Problem(statusCode: 504, title: "The billing provider timed out."),
                _ => Results.Problem(statusCode: 502, title: "The billing provider could not complete the request.")
            };
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Results.Problem(statusCode: 504, title: "The subscription request timed out.");
        }
        catch (DbUpdateException ex)
        {
            LogFailure(context, ex);
            return Results.Problem(statusCode: 503, title: "Subscription billing is temporarily unavailable.");
        }
    }

    private static void LogFailure(HttpContext context, Exception exception, HttpStatusCode? status = null)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionEndpoints");
        logger.LogWarning("Subscription request {TraceId} failed ({Failure}, upstream HTTP {Status}).",
            context.TraceIdentifier, exception.GetType().Name, (int?)status);
    }
}
