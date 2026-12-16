using System;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioProviderException : Exception
{
    public MaxioProviderException(int? statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}

public static class MaxioCall
{
    public static async Task<T> ExecuteAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, DescribeRaw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, "Maxio returned a response that could not be read.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioProviderException(null, "Maxio did not respond in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioProviderException(null, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioProviderException(null, "Maxio credentials are not configured correctly.", ex);
        }
        catch (ApiException ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, $"Maxio returned HTTP {(int)ex.StatusCode}.", ex);
        }
    }

    public static async Task<T> ExecuteAsync<T, TError>(Func<Task<T>> call, Func<TError, string?> describe)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, describe(ex.Error) ?? "Maxio rejected the request.", ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, DescribeRaw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, "Maxio returned a response that could not be read.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MaxioProviderException(null, "Maxio did not respond in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MaxioProviderException(null, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new MaxioProviderException(null, "Maxio credentials are not configured correctly.", ex);
        }
        catch (ApiException ex)
        {
            throw new MaxioProviderException((int)ex.StatusCode, $"Maxio returned HTTP {(int)ex.StatusCode}.", ex);
        }
    }

    public static string DescribeRaw(RawError error)
    {
        try
        {
            var body = error.ReadAsString();
            return string.IsNullOrWhiteSpace(body)
                ? $"Maxio returned HTTP {(int)error.StatusCode}."
                : body;
        }
        catch
        {
            return $"Maxio returned HTTP {(int)error.StatusCode}.";
        }
    }

    public static string DescribeJson<T>(T value) => JsonSerializer.Serialize(value);
}

public static class MaxioResults
{
    public static IResult FromException(MaxioProviderException exception)
    {
        var status = exception.StatusCode;

        if (status is 401 or 403)
        {
            return Results.Json(
                new { error = "Maxio rejected the configured credentials." },
                statusCode: StatusCodes.Status502BadGateway);
        }

        if (status is >= 400 and < 500)
        {
            return Results.Json(new { error = exception.Message }, statusCode: status.Value);
        }

        return Results.Json(
            new { error = exception.Message },
            statusCode: StatusCodes.Status502BadGateway);
    }

    public static IResult BadRequest(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);

    public static IResult NotFound(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status404NotFound);

    public static IResult Conflict(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status409Conflict);
}
