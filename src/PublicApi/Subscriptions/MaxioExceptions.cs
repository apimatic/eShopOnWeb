using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

public class MaxioApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? ResponseBody { get; }

    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string message, string? responseBody)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
    }
}

public class SubscriptionPlanNotFoundException : Exception
{
    public string PlanHandle { get; }

    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found.")
    {
        PlanHandle = planHandle;
    }
}
