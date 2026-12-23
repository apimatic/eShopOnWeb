using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioException : Exception
{
    public string Operation { get; }
    public int PublicStatus { get; }
    public HttpStatusCode? UpstreamStatus { get; }

    public MaxioException(string operation, int publicStatus, HttpStatusCode? upstreamStatus = null)
        : base("The Maxio billing request could not be completed.")
    {
        Operation = operation;
        PublicStatus = publicStatus;
        UpstreamStatus = upstreamStatus;
    }

    public static MaxioException InvalidResponse(string operation) =>
        new(operation, StatusCodes.Status502BadGateway);
}
