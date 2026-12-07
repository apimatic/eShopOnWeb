using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody calls go through: attaches the staff token, re-issues it once when
/// Mindbody rejects it, and turns every SDK failure into a <see cref="StudioException"/> with
/// a caller-safe reason. Writes are POSTs, which the SDK never resends on its own.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time a single app request may spend on Mindbody.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        ILogger<MindbodyGateway> logger)
    {
        Client = client;
        Settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public MindbodySettings Settings { get; }

    public static CancellationTokenSource BudgetFor(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <param name="operation">Receives the staff token.</param>
    /// <param name="isWrite">A transport failure on a write leaves the outcome unknown.</param>
    /// <param name="badRequestStatus">The status a Mindbody 400 maps to.</param>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> operation, CancellationToken ct, bool isWrite = false,
        int badRequestStatus = 409)
    {
        try
        {
            string token = await _tokens.GetTokenAsync(ct);
            try
            {
                return await operation(token);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                                    && LooksLikeBadToken(ex.Error))
            {
                _logger.LogWarning("Mindbody rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                _tokens.Invalidate(token);
                token = await _tokens.GetTokenAsync(ct);
                return await operation(token);
            }
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, badRequestStatus);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Mindbody returned a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(502, "The studio service returned a response that could not be processed.", ex,
                unknownOutcome: isWrite && (int)ex.StatusCode < 300);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Mindbody did not answer in time");
            throw new StudioException(504, "The studio service did not answer in time.", ex, unknownOutcome: isWrite);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Mindbody could not be reached");
            throw new StudioException(502, "The studio service could not be reached.", ex, unknownOutcome: isWrite);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials are missing or were rejected");
            throw new StudioException(502, "The studio service is not available right now.", ex);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // Our own budget ran out (or the caller went away): nothing more is sent.
            throw new StudioException(504, "The studio service did not answer in time.", ex, unknownOutcome: isWrite);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Mindbody issued no", StringComparison.Ordinal))
        {
            throw new StudioException(502, "The studio service is not available right now.", ex);
        }
    }

    private static bool LooksLikeBadToken(RawError error)
    {
        var (_, code) = ReadError(error);
        return code == null || code.Equals("DeniedAccess", StringComparison.OrdinalIgnoreCase)
                            || code.Contains("Token", StringComparison.OrdinalIgnoreCase);
    }

    public static (string? Message, string? Code) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? message = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return (message, code);
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    private StudioException Translate(ApiException<RawError> ex, int badRequestStatus)
    {
        var (message, code) = ReadError(ex.Error);
        _logger.LogWarning("Mindbody refused {Method} {Path}: HTTP {Status} {Code} {Message}", ex.Method, ex.RequestUri?.AbsolutePath,
            (int)ex.StatusCode, code, message);

        string reason = string.IsNullOrWhiteSpace(message) ? "The studio service refused the request." : message!;
        return ex.StatusCode switch
        {
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict => new StudioException(badRequestStatus, reason, ex),
            HttpStatusCode.NotFound => new StudioException(404, reason, ex),
            HttpStatusCode.TooManyRequests => new StudioException(503, "The studio service is busy, please try again shortly.", ex),
            // Our credentials / permissions are not the caller's problem.
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new StudioException(502, "The studio service is not available right now.", ex),
            _ => new StudioException(502, "The studio service is not available right now.", ex)
        };
    }
}
