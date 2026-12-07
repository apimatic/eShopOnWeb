using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Caches the Mindbody staff token and refreshes it before it expires. The process can run for
/// weeks, so the token is never assumed to be valid for the lifetime of the application.
/// </summary>
public sealed class MindbodyTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private string? _authorization;
    private DateTimeOffset _expiresUtc;

    public MindbodyTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options)
    {
        _client = client;
        _options = options.Value;
    }

    public async Task<string> GetAuthorizationAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && TryGetCached(out var cached))
        {
            return cached;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && TryGetCached(out cached))
            {
                return cached;
            }

            var response = await _client.UserToken.IssueToken(
                new IssueTokenRequest
                {
                    SiteId = _options.SiteId!,
                    Body = new IssueRequest
                    {
                        Username = _options.Username,
                        Password = _options.Password
                    }
                },
                cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
            {
                throw new StudioApiException(502, "Mindbody did not return a staff token.");
            }

            var tokenType = string.IsNullOrWhiteSpace(response.TokenType) ? "Bearer" : response.TokenType;
            _authorization = $"{tokenType} {response.AccessToken}";
            _expiresUtc = response.Expires ?? DateTimeOffset.UtcNow.AddMinutes(30);
            return _authorization;
        }
        catch (StudioApiException)
        {
            throw;
        }
        catch (ApiException<IssueTokenError> ex)
        {
            var reason = "Mindbody staff credentials were rejected.";
            if (ex.Error.TryGetApiErrorResponseModel(out var body) &&
                !string.IsNullOrWhiteSpace(body?.Error?.Message))
            {
                reason = body!.Error!.Message!;
            }
            throw new StudioApiException(502, reason);
        }
        catch (ApiException<RawError> ex)
        {
            throw new StudioApiException(502, "Mindbody rejected the staff credentials.");
        }
        catch (ApiException ex)
        {
            throw new StudioApiException(502, "Mindbody rejected the staff credentials.");
        }
        catch (SdkTimeoutException)
        {
            throw new StudioApiException(408, "The studio did not answer in time.");
        }
        catch (SdkConnectionException)
        {
            throw new StudioApiException(502, "The studio could not be reached.");
        }
        catch (AuthSchemeException)
        {
            throw new StudioApiException(502, "The studio API key is not configured correctly.");
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Invalidate()
    {
        _authorization = null;
        _expiresUtc = DateTimeOffset.MinValue;
    }

    private bool TryGetCached(out string authorization)
    {
        var value = _authorization;
        if (value is not null && _expiresUtc - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(5))
        {
            authorization = value;
            return true;
        }

        authorization = string.Empty;
        return false;
    }
}
