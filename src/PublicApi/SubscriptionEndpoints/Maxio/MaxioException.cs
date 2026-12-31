using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioException : Exception
{
    public int PublicStatus { get; }

    private MaxioException(int publicStatus, string title) : base(title)
    {
        PublicStatus = publicStatus;
    }

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public static MaxioException Gateway() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");

    public static MaxioException Timeout() =>
        new(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time.");

    public static MaxioException SignupRejected() =>
        new(StatusCodes.Status422UnprocessableEntity, "The billing provider could not enroll this subscription.");

    public static MaxioException SignupPending() =>
        new(StatusCodes.Status503ServiceUnavailable, "The billing provider is still processing this subscription. Retry the same plan.");

    public static MaxioException FromStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => Unavailable(),
        HttpStatusCode.GatewayTimeout => Timeout(),
        _ => Gateway()
    };
}
