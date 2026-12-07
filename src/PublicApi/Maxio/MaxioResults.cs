using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using BlazorShared.Models;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioProviderException : Exception
{
    public MaxioProviderException(string message, int statusCode, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public sealed class MaxioClaimConflictException : Exception
{
    public MaxioClaimConflictException(string message) : base(message)
    {
    }
}

public sealed class MaxioPaginationLimitException : Exception
{
    public MaxioPaginationLimitException(string message) : base(message)
    {
    }
}

public static class MaxioResults
{
    public static IResult Error(int statusCode, string message)
        => Results.Json(new ErrorDetails { StatusCode = statusCode, Message = message }, statusCode: statusCode);

    public static IResult FromProvider(MaxioProviderException ex)
        => Error(ProviderStatus(ex.StatusCode), ex.Message);

    public static IResult FromException(Exception ex)
    {
        return ex switch
        {
            MaxioClaimConflictException claim => Error(StatusCodes.Status409Conflict, claim.Message),
            MaxioPaginationLimitException limit => Error(StatusCodes.Status422UnprocessableEntity, limit.Message),
            MaxioProviderException provider => FromProvider(provider),
            ApiException<RawError> raw => Error(ProviderStatus((int)raw.StatusCode), RawMessage(raw.Error)),
            ResponseDeserializationException deserialization => Error(
                deserialization.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                    ? (int)deserialization.StatusCode
                    : StatusCodes.Status502BadGateway,
                "Maxio returned a response the app could not read."),
            SdkTimeoutException => Error(StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time."),
            SdkConnectionException => Error(StatusCodes.Status503ServiceUnavailable, "Maxio could not be reached."),
            AuthSchemeException => Error(StatusCodes.Status500InternalServerError, "Maxio credentials are not configured."),
            _ => Error(StatusCodes.Status500InternalServerError, "Unexpected error while calling Maxio.")
        };
    }

    public static IResult FromTypedApiException(ApiException exception, string message)
        => Error(ProviderStatus((int)exception.StatusCode), message);

    public static int ProviderStatus(int providerStatus)
    {
        if (providerStatus is 401 or 403)
        {
            return StatusCodes.Status502BadGateway;
        }

        if (providerStatus == 429)
        {
            return StatusCodes.Status503ServiceUnavailable;
        }

        if (providerStatus >= 400 && providerStatus < 500)
        {
            return providerStatus;
        }

        return StatusCodes.Status502BadGateway;
    }

    public static string RawMessage(RawError raw)
    {
        var text = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? "Maxio rejected the request." : text;
    }

    public static string Messages(ErrorListResponseModel error)
        => error.Errors.Count == 0 ? "Maxio rejected the request." : string.Join("; ", error.Errors);

    public static string Messages(ErrorArrayMapResponseModel error)
    {
        if (error.Errors is null || error.Errors.Count == 0)
        {
            return "Maxio rejected the request.";
        }

        return string.Join("; ", error.Errors.Select(pair => $"{pair.Key}: {pair.Value}"));
    }

    public static string Messages(CustomerErrorResponseModel error)
    {
        if (error.Errors is null)
        {
            return "Maxio rejected the request.";
        }

        if (error.Errors.TryGetListOfString(out var messages) && messages.Count > 0)
        {
            return string.Join("; ", messages);
        }

        if (error.Errors.TryGetCustomerError(out var customerError) && !string.IsNullOrWhiteSpace(customerError.Customer))
        {
            return customerError.Customer!;
        }

        if (error.Errors.TryGetUnknown(out var unknown))
        {
            return unknown.GetRawText();
        }

        return "Maxio rejected the request.";
    }

    public static string Messages(CancelSubscriptionErrorResponse error)
    {
        if (error.TryGetErrorListResponseModel(out var list))
        {
            return Messages(list);
        }

        if (error.TryGetSingleErrorResponseModel(out var single) && !string.IsNullOrWhiteSpace(single.Error))
        {
            return single.Error!;
        }

        if (error.TryGetUnknown(out var unknown))
        {
            return unknown.GetRawText();
        }

        return "Maxio rejected the request.";
    }
}
