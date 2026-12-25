using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;

namespace MaxioAdvancedBilling.Core.Configuration;

public record RetryOptions
{
    public IReadOnlyList<HttpStatusCode> StatusCodesToRetry { get; init; } =
    [
        HttpStatusCode.RequestTimeout,
        (HttpStatusCode)425,
        (HttpStatusCode)429, // HttpStatusCode.TooManyRequests
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];

    public IReadOnlyList<HttpMethod> IdempotentMethods { get; init; } =
    [
        HttpMethod.Get,
        HttpMethod.Head,
        HttpMethod.Put,
        HttpMethod.Delete,
        HttpMethod.Options
    ];

    public int MaxRetries { get; init; } = 3;

    public TimeSpan Delay { get; init; } = TimeSpan.FromSeconds(1);

    public double BackoffFactor { get; init; } = 2;

    public TimeSpan MaxJitter { get; init; } = TimeSpan.FromMilliseconds(500);

    public static RetryOptions Disabled() => new() { MaxRetries = 0 };
}
