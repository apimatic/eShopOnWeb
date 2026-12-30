using System;
using System.Data.Common;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingEndpoint(
    IServiceProvider services,
    UserManager<ApplicationUser> userManager,
    ILogger<BillingEndpoint> logger)
{
    internal async Task<ActionResult<T>> RunAsync<T>(
        HttpContext context,
        Func<BillingService, ApplicationUser, CancellationToken, Task<T>> run,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(25));

        try
        {
            var user = await userManager.GetUserAsync(context.User);
            if (user is null)
            {
                return new UnauthorizedResult();
            }

            if (services.GetRequiredService<MaxioSettings>().ApiKey is null)
            {
                return Problem(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable on this host.");
            }

            return await run(services.GetRequiredService<BillingService>(), user, budget.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, "The billing request timed out.");
        }
        catch (BillingException ex)
        {
            if (ex.StatusCode >= 500)
            {
                logger.LogWarning("Billing request failed with status {StatusCode}, trace {TraceId}.", ex.StatusCode, context.TraceIdentifier);
            }

            return Problem(ex.StatusCode, ex.Message);
        }
        catch (SdkException ex)
        {
            var upstreamStatus = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing provider failure {FailureType}, upstream status {UpstreamStatus}, trace {TraceId}.",
                ex.GetType().Name, upstreamStatus, context.TraceIdentifier);

            return ex switch
            {
                SdkTimeoutException => Problem(StatusCodes.Status504GatewayTimeout, "Maxio timed out."),
                SdkConnectionException => Problem(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable."),
                ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    Problem(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable."),
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } when ex is not ResponseDeserializationException =>
                    Problem(StatusCodes.Status422UnprocessableEntity, "Maxio could not accept the enrollment details."),
                _ => Problem(StatusCodes.Status502BadGateway, "Maxio could not complete the billing request.")
            };
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            logger.LogError("Billing claim storage failed, trace {TraceId}.", context.TraceIdentifier);
            return Problem(StatusCodes.Status503ServiceUnavailable, "Enrollment storage is temporarily unavailable.");
        }
    }

    private static ObjectResult Problem(int status, string title) =>
        new(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
}
