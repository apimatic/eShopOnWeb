using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Fronts every SDK call: staff token, one total deadline, error translation.</summary>
public sealed class MindbodyGateway
{
    /// <summary>Writes are never resent by the SDK; the app settles an unknown outcome itself.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>Removes the SDK's default empty Authorization header (an empty value is not a valid header).</summary>
    private static readonly RequestOptions NoAuthorization = new()
    {
        Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("Authorization", null) },
    };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
    }

    public MindbodyOptions Options => _options.CurrentValue;
    public string SiteId => _options.CurrentValue.SiteId!;

    /// <summary>A linked token that fires after the total budget (shared by all calls of one handler).</summary>
    public CancellationTokenSource Budget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.CurrentValue.TotalBudgetSeconds)));
        return cts;
    }

    /// <summary>A read: if Mindbody refuses the cached token it is dropped and the call is made once more.</summary>
    public async Task<T> Read<T>(string operation, Func<MindbodyPublicApiClient, string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(_client, token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new StudioException(504, "The studio service did not answer in time.");
            }
            catch (Exception ex)
            {
                var translated = MindbodyErrors.Translate(ex, operation, _logger);
                if (translated.ProviderAuthFailure && attempt == 0)
                {
                    _tokens.Invalidate(token);
                    continue;
                }
                throw translated;
            }
        }
    }

    /// <summary>A read that needs no staff token (API key only).</summary>
    public async Task<T> ReadAnonymous<T>(string operation, Func<MindbodyPublicApiClient, RequestOptions, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(_client, NoAuthorization);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio service did not answer in time.");
        }
        catch (Exception ex)
        {
            throw MindbodyErrors.Translate(ex, operation, _logger);
        }
    }

    /// <summary>A write: sent once. A refused token is dropped for the next call but the write is not resent.</summary>
    public async Task<T> Write<T>(string operation, Func<MindbodyPublicApiClient, string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(_client, token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The write may have reached Mindbody.
            throw new StudioException(504, "The studio service did not answer in time.") { OutcomeUnknown = true };
        }
        catch (Exception ex)
        {
            var translated = MindbodyErrors.Translate(ex, operation, _logger);
            if (translated.ProviderAuthFailure) _tokens.Invalidate(token);
            throw translated;
        }
    }
}
