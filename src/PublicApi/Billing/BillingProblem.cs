using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingProblem(int status, string message, int? retryAfterSeconds = null) : Exception(message)
{
    public int Status { get; } = status;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;

    public static BillingProblem InvalidUpstreamResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned incomplete data.");

    public static BillingProblem ConfirmationPending() =>
        new(StatusCodes.Status503ServiceUnavailable, "Billing confirmation is pending. Retry the same plan to check its status.", 2);
}
