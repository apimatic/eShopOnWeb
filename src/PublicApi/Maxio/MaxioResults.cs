using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Translates Maxio SDK failures into caller-facing HTTP results with a reason.
/// </summary>
public static class MaxioResults
{
    private const int MaxMessageLength = 1000;

    public static IResult Fail(int statusCode, string message) =>
        Results.Json(new { error = message }, statusCode: statusCode);

    public static IResult FromException(Exception exception) => exception switch
    {
        ResponseDeserializationException response =>
            Fail((int)response.StatusCode is >= 200 and < 300 ? 502 : MapStatus(response.StatusCode),
                "Maxio returned a response that could not be processed."),
        SdkTimeoutException timeout =>
            Fail(504, $"Maxio did not answer within {timeout.Timeout}."),
        SdkConnectionException =>
            Fail(502, "Maxio could not be reached."),
        AuthSchemeException =>
            Fail(502, "Maxio credentials are not configured correctly."),
        ApiException api =>
            Fail(MapStatus(api.StatusCode), Clean(api.Message)),
        _ => Fail(500, "Unexpected error while contacting Maxio.")
    };

    public static int MapStatus(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code switch
        {
            401 or 403 => 502,
            429 => 503,
            >= 400 and < 500 => code,
            _ => 502
        };
    }

    public static IResult ProviderFailure(HttpStatusCode statusCode, string message) =>
        Fail(MapStatus(statusCode), message);

    public static string Clean(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Maxio rejected the request.";
        }

        var trimmed = message.Trim();
        return trimmed.Length <= MaxMessageLength ? trimmed : trimmed[..MaxMessageLength];
    }

    public static string Describe(RawError raw) => Clean(raw.ReadAsString());

    public static string Describe(ErrorListResponseModel error) => Clean(string.Join("; ", error.Errors));

    public static string Describe(ErrorArrayMapResponseModel error) =>
        Clean(error.Errors is null
            ? "Maxio rejected the request."
            : string.Join("; ", error.Errors.Select(pair => $"{pair.Key}: {pair.Value}")));

    public static string Describe(CustomerErrorResponseModel error)
    {
        if (error.Errors is null)
        {
            return "Maxio rejected the customer.";
        }

        return error.Errors.Match(
            onCustomerError: customer => Clean(customer.Customer),
            onListOfString: messages => Clean(string.Join("; ", messages)),
            otherwise: raw => Clean(raw.ToString()));
    }

    public static string Describe(ProductPricePointErrorResponseCreateProductPricePoint error)
    {
        var messages = new List<string>();
        if (!string.IsNullOrWhiteSpace(error.Errors.PricePoint))
        {
            messages.Add(error.Errors.PricePoint!);
        }

        foreach (var message in error.Errors.Interval ?? Array.Empty<string>())
        {
            messages.Add(message);
        }

        foreach (var message in error.Errors.IntervalUnit ?? Array.Empty<string>())
        {
            messages.Add(message);
        }

        foreach (var message in error.Errors.Name ?? Array.Empty<string>())
        {
            messages.Add(message);
        }

        foreach (var message in error.Errors.Price ?? Array.Empty<string>())
        {
            messages.Add(message);
        }

        foreach (var message in error.Errors.PriceInCents ?? Array.Empty<string>())
        {
            messages.Add(message);
        }

        return Clean(string.Join("; ", messages));
    }

    public static string Describe(CancelSubscriptionErrorResponse error) =>
        error.Match(
            onErrorListResponseModel: list => Clean(string.Join("; ", list.Errors)),
            onSingleErrorResponseModel: single => Clean(single.Error),
            otherwise: raw => Clean(raw.ToString()));
}
