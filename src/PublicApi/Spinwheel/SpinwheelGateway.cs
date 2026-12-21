using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The one class that calls the Spinwheel SDK. Every call runs under a whole-call deadline and through one catch
/// ladder that turns every SDK failure into <see cref="SpinwheelCallException"/>.
/// </summary>
public sealed class SpinwheelGateway
{
    /// <summary>Whole-call budget (all SDK attempts and backoff) for one Spinwheel operation.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);

    private readonly SpinwheelApiClient _client;
    private readonly ILogger<SpinwheelGateway> _logger;

    public SpinwheelGateway(SpinwheelApiClient client, ILogger<SpinwheelGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>Reads the Spinwheel user with all their liabilities (cached profile data; no bureau pull).</summary>
    public Task<UserProfile> GetUserAsync(string userId, CancellationToken requestAborted) =>
        CallAsync("GetUser", isWrite: false, requestAborted, CallBudget, async ct =>
        {
            ApiResult<UserProfileResponse, GetUserError> result = await _client.UserManagement.GetUserAsResult(
                new GetUserRequest { UserId = userId },
                cancellationToken: ct);

            if (result.TryGetResponse(out var response))
            {
                if ((int)result.StatusCode == 206)
                {
                    _logger.LogWarning("Spinwheel returned partial user data (206) for user {SpinwheelUserId}: {Messages}",
                        userId, string.Join("; ", response.Status.Messages?.Select(m => m.Desc) ?? []));
                }
                return response.Data;
            }

            return result.GetResponseOrThrow().Data; // throws the typed ApiException into the ladder below
        });

    public Task UpdateCreditCardAsync(string userId, string creditCardId, string? accountNumber, CardExpiry? expiry) =>
        CallAsync("UpdateCreditCard", isWrite: true, CancellationToken.None, CallBudget, async ct =>
        {
            await _client.UserManagement.UpdateCreditCard(
                new UpdateCreditCardOperationRequest
                {
                    UserId = userId,
                    CreditCardId = creditCardId,
                    Body = new UpdateCreditCardRequest
                    {
                        CardProfile = new UpdateCreditCardProfile
                        {
                            AccountNumber = accountNumber,
                            ExpirationDate = expiry is null
                                ? null
                                : new UpdateCreditCardExpirationDate { Month = expiry.Month, Year = expiry.Year },
                        },
                    },
                },
                cancellationToken: ct);
            return true;
        }, tolerateUnreadableSuccess: true);

    public Task UpdateStudentLoanAsync(string userId, string studentLoanId, string? accountNumber, Address? billingAddress) =>
        CallAsync("UpdateStudentLoan", isWrite: true, CancellationToken.None, CallBudget, async ct =>
        {
            await _client.UserManagement.UpdateStudentLoan(
                new UpdateStudentLoanOperationRequest
                {
                    UserId = userId,
                    StudentLoanId = studentLoanId,
                    Body = new UpdateStudentLoanRequest
                    {
                        AccountNumber = accountNumber,
                        Creditor = billingAddress is null ? null : new CreditorBillingAddress { BillingAddress = billingAddress },
                    },
                },
                cancellationToken: ct);
            return true;
        }, tolerateUnreadableSuccess: true);

    /// <summary>Saves the account number of an auto, home, personal or other ("miscellaneous") loan.</summary>
    public Task UpdateLoanAccountNumberAsync(string userId, DebtKind kind, string debtId, string accountNumber)
    {
        var body = new UpdateLiabilityRequest { LiabilityProfile = new LiabilityProfileRequest { AccountNumber = accountNumber } };
        return kind switch
        {
            DebtKind.AutoLoan => CallAsync("UpdateAutoLoan", isWrite: true, CancellationToken.None, CallBudget, async ct =>
            {
                await _client.UserManagement.UpdateAutoLoan(
                    new SpinwheelApi.Requests.UserManagement.UpdateAutoLoanRequest { UserId = userId, AutoLoanId = debtId, Body = body },
                    cancellationToken: ct);
                return true;
            }, tolerateUnreadableSuccess: true),
            DebtKind.HomeLoan => CallAsync("UpdateHomeLoan", isWrite: true, CancellationToken.None, CallBudget, async ct =>
            {
                await _client.UserManagement.UpdateHomeLoan(
                    new SpinwheelApi.Requests.UserManagement.UpdateHomeLoanRequest { UserId = userId, HomeLoanId = debtId, Body = body },
                    cancellationToken: ct);
                return true;
            }, tolerateUnreadableSuccess: true),
            DebtKind.PersonalLoan => CallAsync("UpdatePersonalLoan", isWrite: true, CancellationToken.None, CallBudget, async ct =>
            {
                await _client.UserManagement.UpdatePersonalLoan(
                    new SpinwheelApi.Requests.UserManagement.UpdatePersonalLoanRequest { UserId = userId, PersonalLoanId = debtId, Body = body },
                    cancellationToken: ct);
                return true;
            }, tolerateUnreadableSuccess: true),
            DebtKind.Other => CallAsync("UpdateMiscellaneousLiability", isWrite: true, CancellationToken.None, CallBudget, async ct =>
            {
                await _client.UserManagement.UpdateMiscellaneousLiability(
                    new SpinwheelApi.Requests.UserManagement.UpdateMiscellaneousLiabilityRequest { UserId = userId, MiscellaneousLiabilityId = debtId, Body = body },
                    cancellationToken: ct);
                return true;
            }, tolerateUnreadableSuccess: true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a loan type that takes only an account number."),
        };
    }

    /// <summary>
    /// Starts a real-time balance refresh of the given credit cards. Sent exactly once (no SDK retries): a resend
    /// with the same <paramref name="extRequestId"/> is refused by Spinwheel and each refresh spends the card's
    /// refresh allowance. The caller settles failures with <see cref="FindRefreshAsync"/>.
    /// </summary>
    public Task<IReadOnlyList<RefreshLiabilitiesTransaction>> RequestBalanceRefreshAsync(
        string userId, string extRequestId, IReadOnlyCollection<string> creditCardIds, TimeSpan budget) =>
        CallAsync("RequestLiabilityRefresh", isWrite: true, CancellationToken.None, budget, async ct =>
        {
            var response = await _client.RealTimeData.RequestLiabilityRefresh(
                new RequestLiabilityRefreshRequest
                {
                    UserId = userId,
                    Body = new RefreshLiabilitiesRequest
                    {
                        ExtRequestId = extRequestId,
                        CreditCards = creditCardIds
                            .Select(id => new RefreshCreditCards { Id = id, Capabilities = [CapabilityRefreshCreditCards.RealtimeBalance] })
                            .ToList(),
                    },
                },
                new RequestOptions { MaxRetries = 0 },
                ct);
            return response.Data;
        });

    /// <summary>
    /// Finds a refresh by the <paramref name="extRequestId"/> it was sent with. Null when Spinwheel holds no refresh
    /// with that id for this user (it never landed).
    /// </summary>
    public async Task<IReadOnlyList<RefreshLiabilitiesTransaction>?> FindRefreshAsync(
        string userId, string extRequestId, TimeSpan budget, CancellationToken cancellationToken)
    {
        try
        {
            return await CallAsync("GetRefreshStatus", isWrite: false, cancellationToken, budget, async ct =>
            {
                var response = await _client.RealTimeData.GetRefreshStatus(
                    new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId },
                    cancellationToken: ct);
                return response.Data;
            });
        }
        catch (SpinwheelCallException ex) when (ex.ProviderStatus == 404)
        {
            return null;
        }
    }

    private async Task<T> CallAsync<T>(
        string operation,
        bool isWrite,
        CancellationToken callerToken,
        TimeSpan budget,
        Func<CancellationToken, Task<T>> call,
        bool tolerateUnreadableSuccess = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(budget);
        try
        {
            return await call(deadline.Token);
        }
        catch (ApiException<GetUserError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdateCreditCardError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdateStudentLoanError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdateAutoLoanError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdateHomeLoanError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdatePersonalLoanError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<UpdateMiscellaneousLiabilityError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<RequestLiabilityRefreshError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onInternalServerErrorResponse: Detail, onLiabilitiesErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ApiException<GetRefreshStatusError> ex)
        {
            throw Refused(operation, ex, ex.Error.Match(onBadRequestResponse: Detail, onInternalServerErrorResponse: Detail,
                onNotFoundResponse: Detail, onUnauthorizedResponse: Detail, otherwise: Detail));
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                if (tolerateUnreadableSuccess)
                {
                    // The write was accepted (2xx); only the echo of the saved record could not be read, and we use none of it.
                    _logger.LogWarning("Spinwheel {Operation} succeeded with HTTP {Status} but its body did not match {TargetType}",
                        operation, status, ex.TargetType.Name);
                    return default!;
                }

                _logger.LogError(ex, "Spinwheel {Operation} answered HTTP {Status} with a body that did not match {TargetType}",
                    operation, status, ex.TargetType.Name);
                throw new SpinwheelCallException("Spinwheel answered, but its response could not be read.", null, null, outcomeUnknown: isWrite, ex);
            }

            _logger.LogWarning("Spinwheel {Operation} failed with HTTP {Status}; the error body did not match {TargetType}",
                operation, status, ex.TargetType.Name);
            throw new SpinwheelCallException(DefaultReason(status, null), status, null, outcomeUnknown: false, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Spinwheel {Operation} timed out after {Timeout}", operation, ex.Timeout);
            throw new SpinwheelCallException("Spinwheel did not answer in time. Please try again.", null, null, outcomeUnknown: isWrite, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex.InnerException, "Spinwheel {Operation} could not be completed: no usable response", operation);
            throw new SpinwheelCallException("Spinwheel could not be reached. Please try again.", null, null, outcomeUnknown: isWrite, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException, "Spinwheel {Operation} not sent: the API key ({Key}) is not available", operation, SpinwheelRegistration.ApiKeyKey);
            throw new SpinwheelCallException("The debt manager is not configured to reach Spinwheel.", null, null, outcomeUnknown: false, ex);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            _logger.LogWarning("Spinwheel {Operation} did not finish within {Budget}", operation, budget);
            throw new SpinwheelCallException("Spinwheel did not answer in time. Please try again.", null, null, outcomeUnknown: isWrite, ex);
        }
    }

    private SpinwheelCallException Refused(string operation, ApiException ex, ProviderDetail detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Spinwheel {Operation} refused with HTTP {Status} {Code}: {Detail}", operation, status, detail.Code, detail.Text);
        var reason = string.IsNullOrWhiteSpace(detail.Text) && string.IsNullOrWhiteSpace(detail.Code)
            ? DefaultReason(status, null)
            : $"Spinwheel refused the request{(detail.Code is null ? string.Empty : $" ({detail.Code})")}{(string.IsNullOrWhiteSpace(detail.Text) ? "." : $": {detail.Text}")}";
        return new SpinwheelCallException(reason, status, detail.Code, outcomeUnknown: false, ex);
    }

    private static string DefaultReason(int status, string? code) => status switch
    {
        401 or 403 => "Spinwheel refused this app's credentials.",
        404 => "Spinwheel does not know the requested record.",
        429 => "Spinwheel is limiting requests right now. Please try again later.",
        >= 500 => "Spinwheel could not process the request right now. Please try again.",
        _ => $"Spinwheel refused the request (HTTP {status}{(code is null ? string.Empty : $", {code}")}).",
    };

    private sealed record ProviderDetail(string? Code, string? Text);

    private static ProviderDetail Detail(BadRequestResponse body) => FromStatus(body.Status.Desc, body.Status.AdditionalProperties);
    private static ProviderDetail Detail(NotFoundResponse body) => FromStatus(body.Status.Desc, body.Status.AdditionalProperties);
    private static ProviderDetail Detail(UnauthorizedResponse body) => FromStatus(body.Status.Desc, body.Status.AdditionalProperties);
    private static ProviderDetail Detail(InternalServerErrorResponse body) => FromStatus(body.Status.Desc, body.Status.AdditionalProperties);

    private static ProviderDetail Detail(LiabilitiesErrorResponse body) =>
        new(body.Status.Desc, JoinMessages(body.Status.Messages?.Select(m => m.Desc)));

    private static ProviderDetail Detail(RawError raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw.ReadAsBytes());
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
                {
                    var desc = status.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    return new ProviderDetail(desc, JoinMessages(ReadMessages(status)));
                }
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    return new ProviderDetail(null, error.GetString());
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway or proxy page): fall through to the status-only reason.
        }

        return new ProviderDetail(null, null);
    }

    private static ProviderDetail FromStatus(string desc, AdditionalProperties extra)
    {
        IEnumerable<string?>? messages = null;
        if (extra.TryGetElement("messages", out var element))
        {
            messages = ReadMessages(element);
        }
        return new ProviderDetail(desc, JoinMessages(messages));
    }

    private static IEnumerable<string?> ReadMessages(JsonElement statusOrMessages)
    {
        var array = statusOrMessages;
        if (statusOrMessages.ValueKind == JsonValueKind.Object && !statusOrMessages.TryGetProperty("messages", out array))
        {
            yield break;
        }
        if (array.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var message in array.EnumerateArray())
        {
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("desc", out var desc) && desc.ValueKind == JsonValueKind.String)
            {
                yield return desc.GetString();
            }
        }
    }

    private static string? JoinMessages(IEnumerable<string?>? messages)
    {
        if (messages is null)
        {
            return null;
        }
        var text = string.Join(" ", messages.Where(m => !string.IsNullOrWhiteSpace(m)));
        return text.Length == 0 ? null : text;
    }
}

/// <summary>A card expiry as Spinwheel takes it: two-digit month and four-digit year.</summary>
public sealed record CardExpiry(string Month, string Year);
