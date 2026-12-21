using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core;
using SpinwheelApi.Core.ErrorResponse;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Core.Models;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>A user profile read from Spinwheel, and whether Spinwheel said it is only partial (HTTP 206).</summary>
public sealed record SpinwheelProfile(UserProfile Profile, bool Partial, string? PartialReason);

/// <summary>
/// The one class that calls the Spinwheel SDK. Every call runs under <see cref="CallBudget"/>; every failure leaves
/// as a <see cref="DebtManagerException"/> carrying a 4xx and a caller-safe reason.
/// </summary>
public sealed class SpinwheelGateway
{
    /// <summary>Per-attempt bound the SDK applies (it retries within the call budget).</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Bound on one whole SDK call, retries and backoff included.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private const int FailedDependency = 424;

    private readonly SpinwheelApiClient _client;
    private readonly ILogger<SpinwheelGateway> _logger;

    public SpinwheelGateway(SpinwheelApiClient client, ILogger<SpinwheelGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public Task<SpinwheelProfile> GetUserAsync(string userId, string notFoundReason, CancellationToken ct) =>
        Bounded("GetUser", userId, async token =>
        {
            ApiResult<UserProfileResponse, GetUserError> result = await _client.UserManagement.GetUserAsResult(
                new GetUserRequest { UserId = userId }, cancellationToken: token);

            if (result.TryGetResponse(out var response))
            {
                var partial = result.StatusCode == HttpStatusCode.PartialContent;
                var reason = partial ? Messages(response.Status?.Messages) ?? response.Status?.Desc : null;
                if (partial)
                    _logger.LogWarning("Spinwheel returned a partial profile for user {SpinwheelUserId}", userId);
                return new SpinwheelProfile(response.Data, partial, reason);
            }

            result.TryGetError(out var error);
            throw FromProvider("GetUser", userId, result.StatusCode, Describe(error), notFoundReason, null);
        }, ct, isWrite: false);

    /// <summary>Finds a balance refresh by its <c>extRequestId</c>; null when Spinwheel holds none under that id.</summary>
    public Task<RefreshLiabilitiesResponse?> FindRefreshAsync(string userId, string extRequestId, CancellationToken ct) =>
        Bounded<RefreshLiabilitiesResponse?>("GetRefreshStatus", extRequestId, async token =>
        {
            var result = await _client.RealTimeData.GetRefreshStatusAsResult(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: token);

            if (result.TryGetResponse(out var response)) return response;
            if (result.StatusCode == HttpStatusCode.NotFound) return null; // no refresh under that id
            result.TryGetError(out var error);
            throw FromProvider("GetRefreshStatus", extRequestId, result.StatusCode, Describe(error), null, null);
        }, ct, isWrite: false);

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Starts a balance refresh under <paramref name="extRequestId"/>. Sent at most once by the SDK
    /// (<c>MaxRetries = 0</c>): a resend would repeat the id, and each refresh spends the card's refresh allowance.
    /// </summary>
    public Task<RefreshLiabilitiesResponse> StartRefreshAsync(string userId, string extRequestId,
        IReadOnlyList<string> creditCardIds) =>
        Bounded("RequestLiabilityRefresh", extRequestId, async token =>
        {
            try
            {
                return await _client.RealTimeData.RequestLiabilityRefresh(
                    new RequestLiabilityRefreshRequest
                    {
                        UserId = userId,
                        Body = new RefreshLiabilitiesRequest
                        {
                            ExtRequestId = extRequestId,
                            CreditCards = creditCardIds
                                .Select(id => new RefreshCreditCards
                                {
                                    Id = id,
                                    Capabilities = [CapabilityRefreshCreditCards.RealtimeBalance],
                                })
                                .ToList(),
                        },
                    },
                    requestOptions: new RequestOptions { MaxRetries = 0 },
                    cancellationToken: token);
            }
            catch (ApiException<RequestLiabilityRefreshError> ex)
            {
                throw FromProvider("RequestLiabilityRefresh", extRequestId, ex.StatusCode, Describe(ex.Error), null, ex);
            }
        }, CancellationToken.None, isWrite: true);

    /// <summary>Saves a debt's account details at Spinwheel (a PATCH that sets these values).</summary>
    public Task UpdateDetailsAsync(string userId, ResolvedDebt debt, ValidatedDetails details) =>
        Bounded<object?>("Update" + debt.Type, debt.DebtId, async token =>
        {
            const string notFound = "Spinwheel does not know this debt.";
            try
            {
                switch (debt.Type)
                {
                    case DebtTypes.CreditCard:
                        await _client.UserManagement.UpdateCreditCard(new UpdateCreditCardOperationRequest
                        {
                            UserId = userId,
                            CreditCardId = debt.DebtId,
                            Body = new UpdateCreditCardRequest
                            {
                                CardProfile = new UpdateCreditCardProfile
                                {
                                    AccountNumber = details.AccountNumber,
                                    ExpirationDate = details.ExpiryMonth is null || details.ExpiryYear is null
                                        ? null
                                        : new UpdateCreditCardExpirationDate { Month = details.ExpiryMonth, Year = details.ExpiryYear },
                                },
                            },
                        }, cancellationToken: token);
                        break;
                    case DebtTypes.StudentLoan:
                        await _client.UserManagement.UpdateStudentLoan(new UpdateStudentLoanOperationRequest
                        {
                            UserId = userId,
                            StudentLoanId = debt.DebtId,
                            Body = new UpdateStudentLoanRequest
                            {
                                AccountNumber = details.AccountNumber,
                                Creditor = details.BillingAddress is null
                                    ? null
                                    : new CreditorBillingAddress { BillingAddress = details.BillingAddress },
                            },
                        }, cancellationToken: token);
                        break;
                    case DebtTypes.AutoLoan:
                        await _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest
                        {
                            UserId = userId,
                            AutoLoanId = debt.DebtId,
                            Body = AccountNumberBody(details),
                        }, cancellationToken: token);
                        break;
                    case DebtTypes.HomeLoan:
                        await _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest
                        {
                            UserId = userId,
                            HomeLoanId = debt.DebtId,
                            Body = AccountNumberBody(details),
                        }, cancellationToken: token);
                        break;
                    case DebtTypes.PersonalLoan:
                        await _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest
                        {
                            UserId = userId,
                            PersonalLoanId = debt.DebtId,
                            Body = AccountNumberBody(details),
                        }, cancellationToken: token);
                        break;
                    default:
                        await _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest
                        {
                            UserId = userId,
                            MiscellaneousLiabilityId = debt.DebtId,
                            Body = AccountNumberBody(details),
                        }, cancellationToken: token);
                        break;
                }
            }
            catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
            {
                // Spinwheel accepted the PATCH; only its reply did not match the declared model. Saved.
                _logger.LogWarning("Spinwheel saved details for debt {DebtId} but its reply could not be read as {TargetType}",
                    debt.DebtId, ex.TargetType.Name);
            }
            catch (ApiException<UpdateCreditCardError> ex) { throw FromProvider("UpdateCreditCard", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            catch (ApiException<UpdateStudentLoanError> ex) { throw FromProvider("UpdateStudentLoan", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            catch (ApiException<UpdateAutoLoanError> ex) { throw FromProvider("UpdateAutoLoan", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            catch (ApiException<UpdateHomeLoanError> ex) { throw FromProvider("UpdateHomeLoan", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            catch (ApiException<UpdatePersonalLoanError> ex) { throw FromProvider("UpdatePersonalLoan", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            catch (ApiException<UpdateMiscellaneousLiabilityError> ex) { throw FromProvider("UpdateMiscellaneousLiability", debt.DebtId, ex.StatusCode, Describe(ex.Error), notFound, ex); }
            return null;
        }, CancellationToken.None, isWrite: true);

    private static UpdateLiabilityRequest AccountNumberBody(ValidatedDetails details) => new()
    {
        LiabilityProfile = new LiabilityProfileRequest { AccountNumber = details.AccountNumber! },
    };

    // ---------------------------------------------------------------- the boundary

    /// <summary>
    /// Runs one SDK call under the call budget. A read is also cut when the caller goes away
    /// (<paramref name="callerToken"/>); a write runs on the budget alone, so a hang-up never cuts it after
    /// Spinwheel may have acted.
    /// </summary>
    private async Task<T> Bounded<T>(string operation, string subject, Func<CancellationToken, Task<T>> call,
        CancellationToken callerToken, bool isWrite)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(CallBudget);
        var started = DateTimeOffset.UtcNow;
        try
        {
            var result = await call(cts.Token);
            _logger.LogInformation("Spinwheel {Operation} for {Subject} succeeded in {ElapsedMs} ms",
                operation, subject, (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (DebtManagerException)
        {
            throw;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw; // the caller's own deadline or hang-up: not a Spinwheel failure
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError("Spinwheel {Operation} for {Subject} exceeded the {Budget} s budget", operation, subject, CallBudget.TotalSeconds);
            throw new DebtManagerException(FailedDependency, "Spinwheel did not answer in time. Please try again.", ex,
                unknownOutcome: isWrite);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError("Spinwheel {Operation} for {Subject} returned HTTP {Status} that could not be read as {TargetType}",
                operation, subject, (int)ex.StatusCode, ex.TargetType.Name);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new DebtManagerException(FailedDependency, "Spinwheel returned data the app cannot read. Please try again later.", ex,
                    providerStatus: ex.StatusCode);
            throw FromProvider(operation, subject, ex.StatusCode, null, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Spinwheel {Operation} for {Subject} timed out after {Timeout}", operation, subject, ex.Timeout);
            throw new DebtManagerException(FailedDependency, "Spinwheel did not answer in time. Please try again.", ex,
                unknownOutcome: isWrite);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError("Spinwheel {Operation} for {Subject} could not reach Spinwheel: {Cause}", operation, subject,
                ex.InnerException?.GetType().Name);
            throw new DebtManagerException(FailedDependency, "Spinwheel could not be reached. Please try again.", ex,
                unknownOutcome: isWrite);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Spinwheel {Operation}: the Spinwheel API key is not available", operation);
            throw new DebtManagerException(FailedDependency, "The debt manager is not able to reach Spinwheel right now.", ex);
        }
        catch (ApiException ex)
        {
            // Any other answered failure (an operation whose typed error was not caught above).
            throw FromProvider(operation, subject, ex.StatusCode, null, null, ex);
        }
    }

    /// <summary>The one mapping from what Spinwheel answered to the endpoint's 4xx and reason.</summary>
    private DebtManagerException FromProvider(string operation, string subject, HttpStatusCode status,
        string? providerReason, string? notFoundReason, Exception? inner)
    {
        var code = (int)status;
        switch (code)
        {
            case 401 or 403:
                _logger.LogError("Spinwheel {Operation} for {Subject} refused the app's credentials (HTTP {Status})", operation, subject, code);
                return new DebtManagerException(FailedDependency, "The debt manager is not able to reach Spinwheel right now.", inner, status);
            case 404:
                _logger.LogWarning("Spinwheel {Operation} for {Subject}: HTTP 404 {Reason}", operation, subject, providerReason);
                return new DebtManagerException(404, notFoundReason ?? providerReason ?? "Spinwheel could not find it.", inner, status);
            case 429:
                _logger.LogWarning("Spinwheel {Operation} for {Subject} was rate limited", operation, subject);
                return new DebtManagerException(429, "Spinwheel is busy. Please try again shortly.", inner, status);
            case >= 400 and < 500:
                _logger.LogWarning("Spinwheel {Operation} for {Subject}: HTTP {Status} {Reason}", operation, subject, code, providerReason);
                return new DebtManagerException(code == 408 ? FailedDependency : code,
                    providerReason is null ? "Spinwheel rejected the request." : $"Spinwheel rejected the request: {providerReason}",
                    inner, status);
            default:
                _logger.LogError("Spinwheel {Operation} for {Subject}: HTTP {Status} {Reason}", operation, subject, code, providerReason);
                return new DebtManagerException(FailedDependency, "Spinwheel could not complete the request. Please try again.", inner, status);
        }
    }

    // ---------------------------------------------------------------- reading Spinwheel's error text

    private static string? Describe(GetUserError? e) => e?.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(GetRefreshStatusError? e) => e?.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(RequestLiabilityRefreshError e) => e.Match(
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onLiabilitiesErrorResponse: l => Messages(l.Status?.Messages) ?? l.Status?.Desc,
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdateCreditCardError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdateStudentLoanError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdateAutoLoanError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdateHomeLoanError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdatePersonalLoanError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    private static string? Describe(UpdateMiscellaneousLiabilityError e) => e.Match(
        onBadRequestResponse: b => Text(b.Status?.Desc, b.Status?.AdditionalProperties),
        onInternalServerErrorResponse: i => Text(i.Status?.Desc, i.Status?.AdditionalProperties),
        onNotFoundResponse: n => Text(n.Status?.Desc, n.Status?.AdditionalProperties),
        onUnauthorizedResponse: _ => null,
        otherwise: Raw);

    /// <summary>Spinwheel puts the human text in <c>status.messages[].desc</c>, falling back to <c>status.desc</c>.</summary>
    private static string? Text(string? desc, AdditionalProperties? extra)
    {
        if (extra is not null && extra.TryGetElement("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            var texts = messages.EnumerateArray()
                .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String)
                .Select(m => m.GetProperty("desc").GetString())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            if (texts.Count > 0) return string.Join(" ", texts);
        }
        return string.IsNullOrWhiteSpace(desc) ? null : desc;
    }

    private static string? Messages(IReadOnlyList<Message>? messages)
    {
        var texts = messages?.Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Desc)).Select(m => m.Desc).ToList();
        return texts is { Count: > 0 } ? string.Join(" ", texts) : null;
    }

    /// <summary>Reads Spinwheel's error text from a body that matched none of the declared shapes, if it is JSON.</summary>
    private static string? Raw(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
            {
                AdditionalProperties? none = null;
                if (status.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                {
                    var texts = messages.EnumerateArray()
                        .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String)
                        .Select(m => m.GetProperty("desc").GetString())
                        .ToList();
                    if (texts.Count > 0) return string.Join(" ", texts);
                }
                return status.TryGetProperty("desc", out var desc) && desc.ValueKind == JsonValueKind.String
                    ? Text(desc.GetString(), none)
                    : null;
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    // ---------------------------------------------------------------- refresh ids

    /// <summary>
    /// The <c>extRequestId</c> for a shopper's <paramref name="sequence"/>th balance refresh: the same intent always
    /// gives the same id, so Spinwheel holds it unique and a repeat can find it.
    /// </summary>
    public static string RefreshId(string spinwheelUserId, int sequence)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{spinwheelUserId}:balance-refresh:{sequence}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }
}
