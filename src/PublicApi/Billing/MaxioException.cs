using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an unexpected billing response.");
}
