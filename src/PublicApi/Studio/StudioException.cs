using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; becomes an HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public StudioException(int status, string code, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
        Code = code;
    }
}

/// <summary>A failure of a Mindbody call. <see cref="Unknown"/> is true when Mindbody may nevertheless have acted.</summary>
public class MindbodyCallException : StudioException
{
    public bool Unknown { get; }
    public int? MindbodyStatus { get; }

    public MindbodyCallException(int status, string code, string reason, bool unknown, int? mindbodyStatus, Exception? inner = null)
        : base(status, code, reason, inner)
    {
        Unknown = unknown;
        MindbodyStatus = mindbodyStatus;
    }
}
