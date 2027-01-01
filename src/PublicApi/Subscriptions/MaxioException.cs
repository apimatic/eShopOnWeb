using System;
using System.Net;
using System.Net.Http.Headers;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioException(
    string operation,
    HttpStatusCode? statusCode = null,
    bool configurationMissing = false,
    RetryConditionHeaderValue? retryAfter = null,
    bool writeRejected = false) : Exception("The Maxio billing request did not complete successfully.")
{
    public string Operation { get; } = operation;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public bool ConfigurationMissing { get; } = configurationMissing;
    public RetryConditionHeaderValue? RetryAfter { get; } = retryAfter;
    public bool WriteRejected { get; } = writeRejected;
}
