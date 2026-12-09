using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A studio request: who is asking (from the JWT) and the request-abort token.</summary>
public class StudioRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public CancellationToken Cancel { get; init; }
}

public class StudioRequest<T> : StudioRequest
{
    public T Body { get; init; } = default!;
}

public class StudioListRequest : StudioRequest
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public int SessionTypeId { get; init; }
}

public class StudioIdRequest : StudioRequest
{
    public long BookingId { get; init; }
}
