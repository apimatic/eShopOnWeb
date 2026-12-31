using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits each site to four concurrent API calls. Register the gate as a singleton.
/// </summary>
public class MaxioConcurrencyGate
{
    public SemaphoreSlim Slots { get; } = new(4, 4);
}

public class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyGate _gate;

    public MaxioConcurrencyHandler(MaxioConcurrencyGate gate) => _gate = gate;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.Slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Slots.Release();
        }
    }
}

/// <summary>
/// Retries reads that hit a transient failure. Writes are never replayed here: their outcome has to be
/// read back first. Throttling (429) is not retried because Maxio asks callers to back off for minutes.
/// </summary>
public class MaxioReadRetryHandler : DelegatingHandler
{
    private static readonly TimeSpan[] Delays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt >= Delays.Length || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < Delays.Length)
            {
            }

            await Task.Delay(Delays[attempt], cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
