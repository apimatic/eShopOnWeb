using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Who is calling, taken from the validated JWT — never from the request body.</summary>
public sealed record SubscriptionCaller(string UserName, CancellationToken RequestAborted)
{
    public static SubscriptionCaller? From(ClaimsPrincipal user, CancellationToken requestAborted)
    {
        var name = user.Identity?.IsAuthenticated == true ? user.Identity.Name : null;
        return string.IsNullOrWhiteSpace(name) ? null : new SubscriptionCaller(name, requestAborted);
    }
}

/// <summary>Error body returned by every subscription endpoint.</summary>
public sealed class BillingErrorResponse
{
    public int StatusCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    /// <summary>True when a write may or may not have happened; repeating the same request is safe.</summary>
    public bool OutcomeUnknown { get; init; }

    public Guid CorrelationId { get; init; }
}

/// <summary>Base for subscription requests: carries the caller resolved from the token.</summary>
public abstract class SubscriptionRequestBase : BaseRequest
{
    [JsonIgnore]
    public SubscriptionCaller? Caller { get; set; }
}

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>
    /// Runs a billing flow with the request's correlation id in the logging scope and turns
    /// <see cref="BillingException"/> into the endpoint's error response. Nothing else from the SDK reaches
    /// the caller.
    /// </summary>
    public static async Task<IResult> RunAsync(SubscriptionRequestBase request, ILogger logger, Func<SubscriptionCaller, Task<IResult>> work)
    {
        var correlationId = request.CorrelationId();
        if (request.Caller is null)
        {
            return Error(StatusCodes.Status401Unauthorized, "The access token does not identify a user.", correlationId);
        }

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId });
        try
        {
            return await work(request.Caller);
        }
        catch (BillingException ex)
        {
            logger.LogInformation("Subscription request {CorrelationId} failed with {Status}: {Message}",
                correlationId, ex.StatusCode, ex.Message);
            return Results.Json(new BillingErrorResponse
            {
                StatusCode = ex.StatusCode,
                Message = ex.Message,
                Errors = ex.Errors,
                OutcomeUnknown = ex.OutcomeUnknown,
                CorrelationId = correlationId,
            }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Error(int statusCode, string message, Guid correlationId) =>
        Results.Json(new BillingErrorResponse { StatusCode = statusCode, Message = message, CorrelationId = correlationId },
            statusCode: statusCode);
}
