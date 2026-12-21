using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core.ErrorResponse;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Core.Models;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>
/// The one class that calls the Spinwheel SDK. Every call runs under a total time budget and every failure
/// leaves here as a <see cref="SpinwheelFailure"/>, so callers handle one failure type.
/// </summary>
public class SpinwheelGateway
{
    /// <summary>Total budget for one read, retries included (per-attempt timeout is set on the client).</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);

    /// <summary>Total budget for one write. Writes run on the budget alone, never on the caller's abort token.</summary>
    internal static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(20);

    private readonly SpinwheelApiClient _client;
    private readonly ILogger<SpinwheelGateway> _logger;

    public SpinwheelGateway(SpinwheelApiClient client, ILogger<SpinwheelGateway> logger)
    {
        _client = client;
        _logger = logger;
    }

    public Task<UserProfile> GetUserAsync(string userId, CancellationToken cancellationToken) =>
        ReadAsync("GetUser", async ct =>
            {
                var response = await _client.UserManagement.GetUser(
                    new GetUserRequest { UserId = userId }, cancellationToken: ct);
                return response.Data;
            },
            ex => ex is ApiException<GetUserError> e
                ? e.Error.Match(
                    onBadRequestResponse: b => Failure(e, "GetUser", b.Status.Desc, b.Status.AdditionalProperties),
                    onInternalServerErrorResponse: s => Failure(e, "GetUser", s.Status.Desc, s.Status.AdditionalProperties),
                    onNotFoundResponse: n => Failure(e, "GetUser", n.Status.Desc, n.Status.AdditionalProperties),
                    onUnauthorizedResponse: u => Failure(e, "GetUser", u.Status.Desc, u.Status.AdditionalProperties),
                    otherwise: raw => RawFailure(e, "GetUser", raw))
                : null,
            cancellationToken);

    public Task UpdateCreditCardAsync(string userId, string creditCardId, string? accountNumber,
        CardExpiry? expiry) =>
        WriteAsync("UpdateCreditCard", ct => _client.UserManagement.UpdateCreditCard(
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
                cancellationToken: ct),
            ex => ex is ApiException<UpdateCreditCardError> e
                ? e.Error.Match(
                    onBadRequestResponse: b => Failure(e, "UpdateCreditCard", b.Status.Desc, b.Status.AdditionalProperties),
                    onInternalServerErrorResponse: s => Failure(e, "UpdateCreditCard", s.Status.Desc, s.Status.AdditionalProperties),
                    onNotFoundResponse: n => Failure(e, "UpdateCreditCard", n.Status.Desc, n.Status.AdditionalProperties),
                    onUnauthorizedResponse: u => Failure(e, "UpdateCreditCard", u.Status.Desc, u.Status.AdditionalProperties),
                    otherwise: raw => RawFailure(e, "UpdateCreditCard", raw))
                : null);

    public Task UpdateStudentLoanAsync(string userId, string studentLoanId, string? accountNumber,
        BillingAddressDetails? billingAddress) =>
        WriteAsync("UpdateStudentLoan", ct => _client.UserManagement.UpdateStudentLoan(
                new UpdateStudentLoanOperationRequest
                {
                    UserId = userId,
                    StudentLoanId = studentLoanId,
                    Body = new UpdateStudentLoanRequest
                    {
                        AccountNumber = accountNumber,
                        Creditor = billingAddress is null
                            ? null
                            : new CreditorBillingAddress
                            {
                                BillingAddress = new Address
                                {
                                    AddressLine1 = billingAddress.Line1,
                                    AddressLine2 = billingAddress.Line2,
                                    City = billingAddress.City,
                                    State = billingAddress.State,
                                    Zip = billingAddress.Zip,
                                    ZipExtension = billingAddress.ZipExtension,
                                },
                            },
                    },
                },
                cancellationToken: ct),
            ex => ex is ApiException<UpdateStudentLoanError> e
                ? e.Error.Match(
                    onBadRequestResponse: b => Failure(e, "UpdateStudentLoan", b.Status.Desc, b.Status.AdditionalProperties),
                    onInternalServerErrorResponse: s => Failure(e, "UpdateStudentLoan", s.Status.Desc, s.Status.AdditionalProperties),
                    onNotFoundResponse: n => Failure(e, "UpdateStudentLoan", n.Status.Desc, n.Status.AdditionalProperties),
                    onUnauthorizedResponse: u => Failure(e, "UpdateStudentLoan", u.Status.Desc, u.Status.AdditionalProperties),
                    otherwise: raw => RawFailure(e, "UpdateStudentLoan", raw))
                : null);

    /// <summary>Saves the account number of an auto, home, personal or other loan.</summary>
    public Task UpdateLoanAccountNumberAsync(DebtKind kind, string userId, string debtId, string accountNumber)
    {
        var body = new UpdateLiabilityRequest
        {
            LiabilityProfile = new LiabilityProfileRequest { AccountNumber = accountNumber },
        };
        return kind switch
        {
            DebtKind.AutoLoan => WriteAsync("UpdateAutoLoan", ct => _client.UserManagement.UpdateAutoLoan(
                    new UpdateAutoLoanRequest { UserId = userId, AutoLoanId = debtId, Body = body },
                    cancellationToken: ct),
                ex => ex is ApiException<UpdateAutoLoanError> e
                    ? e.Error.Match(
                        onBadRequestResponse: b => Failure(e, "UpdateAutoLoan", b.Status.Desc, b.Status.AdditionalProperties),
                        onInternalServerErrorResponse: s => Failure(e, "UpdateAutoLoan", s.Status.Desc, s.Status.AdditionalProperties),
                        onNotFoundResponse: n => Failure(e, "UpdateAutoLoan", n.Status.Desc, n.Status.AdditionalProperties),
                        onUnauthorizedResponse: u => Failure(e, "UpdateAutoLoan", u.Status.Desc, u.Status.AdditionalProperties),
                        otherwise: raw => RawFailure(e, "UpdateAutoLoan", raw))
                    : null),
            DebtKind.HomeLoan => WriteAsync("UpdateHomeLoan", ct => _client.UserManagement.UpdateHomeLoan(
                    new UpdateHomeLoanRequest { UserId = userId, HomeLoanId = debtId, Body = body },
                    cancellationToken: ct),
                ex => ex is ApiException<UpdateHomeLoanError> e
                    ? e.Error.Match(
                        onBadRequestResponse: b => Failure(e, "UpdateHomeLoan", b.Status.Desc, b.Status.AdditionalProperties),
                        onInternalServerErrorResponse: s => Failure(e, "UpdateHomeLoan", s.Status.Desc, s.Status.AdditionalProperties),
                        onNotFoundResponse: n => Failure(e, "UpdateHomeLoan", n.Status.Desc, n.Status.AdditionalProperties),
                        onUnauthorizedResponse: u => Failure(e, "UpdateHomeLoan", u.Status.Desc, u.Status.AdditionalProperties),
                        otherwise: raw => RawFailure(e, "UpdateHomeLoan", raw))
                    : null),
            DebtKind.PersonalLoan => WriteAsync("UpdatePersonalLoan", ct => _client.UserManagement.UpdatePersonalLoan(
                    new UpdatePersonalLoanRequest { UserId = userId, PersonalLoanId = debtId, Body = body },
                    cancellationToken: ct),
                ex => ex is ApiException<UpdatePersonalLoanError> e
                    ? e.Error.Match(
                        onBadRequestResponse: b => Failure(e, "UpdatePersonalLoan", b.Status.Desc, b.Status.AdditionalProperties),
                        onInternalServerErrorResponse: s => Failure(e, "UpdatePersonalLoan", s.Status.Desc, s.Status.AdditionalProperties),
                        onNotFoundResponse: n => Failure(e, "UpdatePersonalLoan", n.Status.Desc, n.Status.AdditionalProperties),
                        onUnauthorizedResponse: u => Failure(e, "UpdatePersonalLoan", u.Status.Desc, u.Status.AdditionalProperties),
                        otherwise: raw => RawFailure(e, "UpdatePersonalLoan", raw))
                    : null),
            DebtKind.Other => WriteAsync("UpdateMiscellaneousLiability", ct => _client.UserManagement.UpdateMiscellaneousLiability(
                    new UpdateMiscellaneousLiabilityRequest { UserId = userId, MiscellaneousLiabilityId = debtId, Body = body },
                    cancellationToken: ct),
                ex => ex is ApiException<UpdateMiscellaneousLiabilityError> e
                    ? e.Error.Match(
                        onBadRequestResponse: b => Failure(e, "UpdateMiscellaneousLiability", b.Status.Desc, b.Status.AdditionalProperties),
                        onInternalServerErrorResponse: s => Failure(e, "UpdateMiscellaneousLiability", s.Status.Desc, s.Status.AdditionalProperties),
                        onNotFoundResponse: n => Failure(e, "UpdateMiscellaneousLiability", n.Status.Desc, n.Status.AdditionalProperties),
                        onUnauthorizedResponse: u => Failure(e, "UpdateMiscellaneousLiability", u.Status.Desc, u.Status.AdditionalProperties),
                        otherwise: raw => RawFailure(e, "UpdateMiscellaneousLiability", raw))
                    : null),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only loans take an account number this way."),
        };
    }

    /// <summary>Asks Spinwheel for a real-time balance on each credit card. <paramref name="extRequestId"/> is the refresh's key.</summary>
    public Task<IReadOnlyList<RefreshLiabilitiesTransaction>> RequestBalanceRefreshAsync(string userId,
        string extRequestId, IReadOnlyList<string> creditCardIds) =>
        WriteAsync("RequestLiabilityRefresh", async ct =>
            {
                var response = await _client.RealTimeData.RequestLiabilityRefresh(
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
                    cancellationToken: ct);
                return response.Data;
            },
            ex => ex is ApiException<RequestLiabilityRefreshError> e
                ? e.Error.Match(
                    onInternalServerErrorResponse: s => Failure(e, "RequestLiabilityRefresh", s.Status.Desc, s.Status.AdditionalProperties),
                    onLiabilitiesErrorResponse: l => Failure(e, "RequestLiabilityRefresh", l.Status.Desc, l.Status.Messages),
                    onNotFoundResponse: n => Failure(e, "RequestLiabilityRefresh", n.Status.Desc, n.Status.AdditionalProperties),
                    onUnauthorizedResponse: u => Failure(e, "RequestLiabilityRefresh", u.Status.Desc, u.Status.AdditionalProperties),
                    otherwise: raw => RawFailure(e, "RequestLiabilityRefresh", raw))
                : null,
            unreadableSuccessIsSuccess: false);

    public Task<IReadOnlyList<RefreshLiabilitiesTransaction>> GetRefreshStatusAsync(string userId,
        string extRequestId, CancellationToken cancellationToken) =>
        ReadAsync("GetRefreshStatus", async ct =>
            {
                var response = await _client.RealTimeData.GetRefreshStatus(
                    new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId },
                    cancellationToken: ct);
                return response.Data;
            },
            ex => ex is ApiException<GetRefreshStatusError> e
                ? e.Error.Match(
                    onBadRequestResponse: b => Failure(e, "GetRefreshStatus", b.Status.Desc, b.Status.AdditionalProperties),
                    onInternalServerErrorResponse: s => Failure(e, "GetRefreshStatus", s.Status.Desc, s.Status.AdditionalProperties),
                    onNotFoundResponse: n => Failure(e, "GetRefreshStatus", n.Status.Desc, n.Status.AdditionalProperties),
                    onUnauthorizedResponse: u => Failure(e, "GetRefreshStatus", u.Status.Desc, u.Status.AdditionalProperties),
                    otherwise: raw => RawFailure(e, "GetRefreshStatus", raw))
                : null,
            cancellationToken);

    private async Task<T> ReadAsync<T>(string operation, Func<CancellationToken, Task<T>> call,
        Func<ApiException, SpinwheelFailure?> typed, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Log(new SpinwheelFailure(SpinwheelFailureKind.Unavailable, operation, null, null,
                $"Spinwheel did not answer within {ReadBudget.TotalSeconds:0} seconds."));
        }
        catch (Exception ex) when (ex is SdkException && ex is not OperationCanceledException)
        {
            throw Log(Translate(operation, ex, typed, isWrite: false));
        }
    }

    private Task WriteAsync<TResponse>(string operation, Func<CancellationToken, Task<TResponse>> call,
        Func<ApiException, SpinwheelFailure?> typed) =>
        WriteAsync(operation, call, typed, unreadableSuccessIsSuccess: true);

    /// <param name="unreadableSuccessIsSuccess">
    /// True when the caller needs nothing from the answer: a 2xx whose body cannot be read is then a success.
    /// False when the caller reads the answer: that case becomes an unknown outcome to settle by a find.
    /// </param>
    private async Task<TResponse> WriteAsync<TResponse>(string operation, Func<CancellationToken, Task<TResponse>> call,
        Func<ApiException, SpinwheelFailure?> typed, bool unreadableSuccessIsSuccess)
    {
        // A write never takes the caller's abort token: a shopper's app that hangs up must not cut a write
        // Spinwheel may already be carrying out; its retry then finds the result.
        using var budget = new CancellationTokenSource(WriteBudget);
        try
        {
            return await call(budget.Token);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            // Spinwheel accepted the write; only its answer could not be read.
            _logger.LogWarning("Spinwheel {Operation} succeeded with HTTP {Status} but its body did not match {TargetType}.",
                operation, (int)ex.StatusCode, ex.TargetType.Name);
            if (unreadableSuccessIsSuccess)
            {
                return default!;
            }
            throw Log(new SpinwheelFailure(SpinwheelFailureKind.UnknownOutcome, operation, (int)ex.StatusCode, null,
                "Spinwheel accepted the request but its answer could not be read.", ex));
        }
        catch (OperationCanceledException ex)
        {
            throw Log(new SpinwheelFailure(SpinwheelFailureKind.UnknownOutcome, operation, null, null,
                $"Spinwheel did not answer within {WriteBudget.TotalSeconds:0} seconds.", ex));
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Log(Translate(operation, ex, typed, isWrite: true));
        }
    }

    private static SpinwheelFailure Translate(string operation, Exception ex,
        Func<ApiException, SpinwheelFailure?> typed, bool isWrite) => ex switch
    {
        ApiException api when typed(api) is { } failure => failure,
        ApiException<RawError> raw => RawFailure(raw, operation, raw.Error),
        ResponseDeserializationException rde => (int)rde.StatusCode is >= 200 and < 300
            ? new SpinwheelFailure(SpinwheelFailureKind.Unavailable, operation, (int)rde.StatusCode, null,
                "Spinwheel answered with data the app could not read.", rde)
            // The provider rejected the request; only the error detail was lost. Keep the status.
            : FromStatus(operation, (int)rde.StatusCode, null, "Spinwheel refused the request.", rde),
        AuthSchemeException auth => new SpinwheelFailure(SpinwheelFailureKind.Credentials, operation, null, null,
            "The app's Spinwheel credentials are not configured.", auth),
        SdkConnectionException conn => isWrite
            ? new SpinwheelFailure(SpinwheelFailureKind.UnknownOutcome, operation, null, null,
                "The connection to Spinwheel failed before it confirmed the change.", conn)
            : new SpinwheelFailure(SpinwheelFailureKind.Unavailable, operation, null, null,
                "Spinwheel could not be reached.", conn),
        ApiException other => FromStatus(operation, (int)other.StatusCode, null, "Spinwheel refused the request.", other),
        _ => new SpinwheelFailure(SpinwheelFailureKind.Unavailable, operation, null, null,
            "Spinwheel could not be reached.", ex),
    };

    private static SpinwheelFailure Failure(ApiException ex, string operation, string? desc,
        AdditionalProperties extra) =>
        FromStatus(operation, (int)ex.StatusCode, desc, Describe(desc, ReadMessages(extra)), ex);

    private static SpinwheelFailure Failure(ApiException ex, string operation, string? desc,
        IReadOnlyList<Message>? messages) =>
        FromStatus(operation, (int)ex.StatusCode, desc,
            Describe(desc, messages?.Select(m => m.Desc).Where(d => !string.IsNullOrWhiteSpace(d)).ToList() ?? []), ex);

    private static SpinwheelFailure RawFailure(ApiException ex, string operation, RawError raw)
    {
        string? desc = null;
        var messages = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
                {
                    desc = status.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    messages.AddRange(ReadMessages(status));
                }
                else if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    desc = error.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (a gateway or proxy page): the status alone decides.
        }
        return FromStatus(operation, (int)raw.StatusCode, desc, Describe(desc, messages), ex);
    }

    private static SpinwheelFailure FromStatus(string operation, int status, string? desc, string reason, Exception inner)
    {
        var kind = status switch
        {
            401 or 403 => SpinwheelFailureKind.Credentials,
            404 => SpinwheelFailureKind.NotFound,
            409 => SpinwheelFailureKind.Conflict,
            429 => SpinwheelFailureKind.RateLimited,
            >= 400 and < 500 => SpinwheelFailureKind.Rejected,
            _ => SpinwheelFailureKind.Unavailable,
        };
        return new SpinwheelFailure(kind, operation, status, desc, reason, inner);
    }

    private static IReadOnlyList<string> ReadMessages(AdditionalProperties extra) =>
        extra.TryGetElement("messages", out var messages) ? ReadMessageArray(messages) : [];

    private static IEnumerable<string> ReadMessages(JsonElement status) =>
        status.TryGetProperty("messages", out var messages) ? ReadMessageArray(messages) : [];

    private static IReadOnlyList<string> ReadMessageArray(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return messages.EnumerateArray()
            .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("desc", out var d) && d.ValueKind == JsonValueKind.String)
            .Select(m => m.GetProperty("desc").GetString()!)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();
    }

    private static string Describe(string? desc, IReadOnlyCollection<string> messages)
    {
        if (messages.Count > 0)
        {
            return string.Join(" ", messages.Select(m => m.TrimEnd('.') + "."));
        }
        return string.IsNullOrWhiteSpace(desc) ? "No reason was given." : desc!;
    }

    private SpinwheelFailure Log(SpinwheelFailure failure)
    {
        var level = failure.Kind switch
        {
            SpinwheelFailureKind.Rejected or SpinwheelFailureKind.NotFound or SpinwheelFailureKind.Conflict
                or SpinwheelFailureKind.RateLimited => LogLevel.Warning,
            _ => LogLevel.Error,
        };
        // Expected refusals are logged without a stack trace; outages and credential problems keep it.
        _logger.Log(level, level >= LogLevel.Error ? failure.InnerException : null,
            "Spinwheel {Operation} failed: {Kind}, HTTP {Status}, code {Code}: {Reason}",
            failure.Operation, failure.Kind, failure.ProviderStatus, failure.ProviderCode, failure.Reason);
        return failure;
    }
}
