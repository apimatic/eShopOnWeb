using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum SubscriptionFailure { BadRequest, NotFound, Rejected, Unavailable, Timeout }

/// <summary>A caller-safe failure of a subscription operation; mapped to an HTTP status by the exception middleware.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }

    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }

    public int StatusCode => Failure switch
    {
        SubscriptionFailure.BadRequest => 400,
        SubscriptionFailure.NotFound => 404,
        SubscriptionFailure.Rejected => 422,
        SubscriptionFailure.Timeout => 504,
        _ => 502,
    };
}
