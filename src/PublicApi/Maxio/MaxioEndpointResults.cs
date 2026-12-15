using System;
using System.Collections.Generic;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioEndpointResults
{
    public static IResult FromException(MaxioApiException exception)
    {
        var status = exception.StatusCode is >= 400 and < 500 ? exception.StatusCode : 502;
        return Results.Json(
            new ErrorDetails { StatusCode = status, Message = exception.Message },
            statusCode: status);
    }
}
