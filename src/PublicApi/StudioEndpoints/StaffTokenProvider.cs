using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Issues and caches the staff user token Mindbody requires for staff-level calls.
/// The token is refreshed in-process before it expires, so a process that runs for
/// weeks keeps working without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StudioSettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expiresAt;

    public StaffTokenProvider(
        MindbodyPublicApiClient client,
        IOptions<StudioSettings> settings,
        ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var token = Volatile.Read(ref _token);
        if (IsUsable(token))
        {
            return token!;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            token = _token;
            if (IsUsable(token))
            {
                return token!;
            }

            var response = await _client.UserToken.IssueToken(
                new IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest
                    {
                        Username = _settings.Username,
                        Password = _settings.Password
                    }
                },
                cancellationToken: cancellationToken);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioException(424, "Mindbody did not return a staff access token.");
            }

            _expiresAt = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            Volatile.Write(ref _token, response.AccessToken);
            _logger.LogInformation("Issued a Mindbody staff token expiring at {ExpiresAt}.", _expiresAt);
            return response.AccessToken;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            throw TranslateIssueTokenError(ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw new StudioException(424, DescribeRawError(ex));
        }
        catch (ResponseDeserializationException ex)
        {
            throw new StudioException(424, "Mindbody returned an unreadable token response.");
        }
        catch (SdkTimeoutException ex)
        {
            throw new StudioException(424, $"Mindbody did not answer the token request within {ex.Timeout}.");
        }
        catch (SdkConnectionException)
        {
            throw new StudioException(424, "Mindbody could not be reached for the staff token.");
        }
        catch (AuthSchemeException)
        {
            throw new StudioException(424, "The Mindbody API key is not configured correctly.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string token)
    {
        if (string.Equals(_token, token, StringComparison.Ordinal))
        {
            Volatile.Write(ref _token, null);
            _expiresAt = DateTimeOffset.MinValue;
        }
    }

    private bool IsUsable(string? token)
        => !string.IsNullOrWhiteSpace(token)
           && _expiresAt > DateTimeOffset.UtcNow.AddMinutes(5);

    private static StudioException TranslateIssueTokenError(ApiException<IssueTokenError> ex)
    {
        if (ex.Error.TryGetApiErrorResponseModel(out var body) && body.Error is { } error)
        {
            var message = string.IsNullOrWhiteSpace(error.Message)
                ? $"Mindbody rejected the staff credentials ({error.Code})."
                : $"{error.Code}: {error.Message}";
            return new StudioException(424, message);
        }

        if (ex.Error.TryGetRawError(out var raw))
        {
            return new StudioException(424, DescribeRawError(raw));
        }

        return new StudioException(424, $"Mindbody rejected the staff credentials (HTTP {(int)ex.StatusCode}).");
    }

    private static string DescribeRawError(ApiException<RawError> ex)
        => DescribeRawError(ex.Error);

    private static string DescribeRawError(RawError? raw)
    {
        if (raw is null)
        {
            return "Mindbody rejected the request.";
        }

        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            if (body?.Error is { } error)
            {
                var parts = new[] { error.Code, error.Message, error.ReasonCode };
                var text = string.Join(": ", Array.FindAll(parts, p => !string.IsNullOrWhiteSpace(p)));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch (Exception)
        {
            // The body may not be JSON; fall through to its raw text.
        }

        try
        {
            var text = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch (Exception)
        {
        }

        return $"Mindbody rejected the request (HTTP {(int)raw.StatusCode}).";
    }
}
