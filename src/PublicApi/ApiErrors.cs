using System;
using System.Collections.Generic;
using System.Text.Json;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi;

/// <summary>
/// The error body of the subscription endpoints: the API's existing <see cref="ErrorDetails"/> shape
/// (<c>StatusCode</c>, <c>Message</c>) plus a stable machine-readable <c>Code</c> and, for a request the
/// billing provider rejected, its validation messages in <c>Errors</c>.
/// </summary>
public class ApiErrorDetails : ErrorDetails
{
    public string Code { get; set; } = string.Empty;
    public IReadOnlyList<string> Errors { get; set; } = Array.Empty<string>();

    public override string ToString() => JsonSerializer.Serialize(this, typeof(ApiErrorDetails));
}

public static class ApiErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string UnknownPlan = "unknown_plan";
    public const string BillingRejected = "billing_rejected";
    public const string BillingUnavailable = "billing_unavailable";
    public const string BillingBusy = "billing_busy";
    public const string BillingTimeout = "billing_timeout";

    public static ApiErrorDetails Create(int statusCode, string code, string message, IReadOnlyList<string>? errors = null) =>
        new()
        {
            StatusCode = statusCode,
            Code = code,
            Message = message,
            Errors = errors ?? Array.Empty<string>(),
        };

    public static IResult Result(int statusCode, string code, string message, IReadOnlyList<string>? errors = null) =>
        Results.Content(Create(statusCode, code, message, errors).ToString(), "application/json", statusCode: statusCode);
}
