using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public sealed partial class DebtManager
{
    private const string SaveAction = "save the account details";

    /// <summary>Validated details, ready to send.</summary>
    internal sealed record DetailsUpdate(string? AccountNumber, Address? BillingAddress, string? ExpiryMonth, string? ExpiryYear);

    [GeneratedRegex(@"^(0[1-9]|1[0-2])/(\d{4})$")]
    private static partial Regex CardExpiryPattern();

    [GeneratedRegex(@"^(\d{5})(?:-(\d{4}))?$")]
    private static partial Regex ZipPattern();

    /// <summary>The details each debt type's Spinwheel update accepts.</summary>
    private static IReadOnlyList<string> AcceptedDetails(string type) => type switch
    {
        DebtTypes.CreditCard => new[] { DetailNames.AccountNumber, DetailNames.CardExpiry },
        DebtTypes.StudentLoan => new[] { DetailNames.AccountNumber, DetailNames.BillingAddress },
        _ => new[] { DetailNames.AccountNumber },
    };

    /// <summary>Checks the shopper's input before anything is sent; 400 with a reason when it cannot be sent.</summary>
    internal static DetailsUpdate Validate(string debtType, DebtDetailsDto? details)
    {
        var sent = new List<string>();
        if (details?.AccountNumber is not null) sent.Add(DetailNames.AccountNumber);
        if (details?.BillingAddress is not null) sent.Add(DetailNames.BillingAddress);
        if (details?.CardExpiry is not null) sent.Add(DetailNames.CardExpiry);
        if (details is null || sent.Count == 0)
        {
            throw DebtManagerException.BadRequest("Send at least one of accountNumber, billingAddress or cardExpiry.");
        }

        var accepted = AcceptedDetails(debtType);
        var refused = sent.Where(s => !accepted.Contains(s)).ToList();
        if (refused.Count > 0)
        {
            throw DebtManagerException.BadRequest(
                $"Spinwheel does not take {string.Join(" or ", refused)} for a {debtType} debt; it takes {string.Join(" and ", accepted)}.");
        }

        string? accountNumber = null;
        if (details.AccountNumber is not null)
        {
            accountNumber = details.AccountNumber.Trim();
            if (debtType == DebtTypes.CreditCard)
            {
                accountNumber = accountNumber.Replace(" ", string.Empty).Replace("-", string.Empty);
                if (accountNumber.Length == 0 || !accountNumber.All(char.IsAsciiDigit))
                {
                    throw DebtManagerException.BadRequest("accountNumber for a credit card must be the full card number, digits only.");
                }
            }
            else if (accountNumber.Length == 0 || accountNumber.Length > 64)
            {
                throw DebtManagerException.BadRequest("accountNumber must be between 1 and 64 characters.");
            }
        }

        string? month = null, year = null;
        if (details.CardExpiry is not null)
        {
            var match = CardExpiryPattern().Match(details.CardExpiry.Trim());
            if (!match.Success)
            {
                throw DebtManagerException.BadRequest("cardExpiry must be MM/YYYY, for example 07/2029.");
            }
            month = match.Groups[1].Value;
            year = match.Groups[2].Value;
        }

        Address? address = null;
        if (details.BillingAddress is { } a)
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(a.Line1)) missing.Add("line1");
            if (string.IsNullOrWhiteSpace(a.City)) missing.Add("city");
            if (string.IsNullOrWhiteSpace(a.State)) missing.Add("state");
            if (string.IsNullOrWhiteSpace(a.Zip)) missing.Add("zip");
            if (missing.Count > 0)
            {
                throw DebtManagerException.BadRequest($"billingAddress needs {string.Join(", ", missing)}.");
            }
            if (!State.TryGetKnownValue(a.State!.Trim().ToUpperInvariant(), out var state) || state is null)
            {
                throw DebtManagerException.BadRequest("billingAddress.state must be a two-letter US state code, for example MA.");
            }
            var zip = ZipPattern().Match(a.Zip!.Trim());
            if (!zip.Success)
            {
                throw DebtManagerException.BadRequest("billingAddress.zip must be a 5-digit ZIP code (optionally ZIP+4).");
            }
            address = new Address
            {
                AddressLine1 = a.Line1!.Trim(),
                AddressLine2 = string.IsNullOrWhiteSpace(a.Line2) ? null : a.Line2.Trim(),
                City = a.City!.Trim(),
                State = state,
                Zip = zip.Groups[1].Value,
                ZipExtension = zip.Groups[2].Success ? zip.Groups[2].Value : null,
            };
        }

        return new DetailsUpdate(accountNumber, address, month, year);
    }

    /// <summary>
    /// Saves one debt's details. Each update sets absolute values, so a repeat converges on the same
    /// state: repeats for one debt take turns, and a call whose outcome is unknown (no answer) is sent
    /// once more and then checked against what Spinwheel shows for the debt.
    /// </summary>
    private Task<bool> SaveAsync(string userId, Liability debt, DetailsUpdate update) =>
        _turns.RunAsync($"save:{userId}:{debt.DebtId}", async () =>
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await WriteOnceAsync(userId, debt, update);
                    _logger.LogInformation("Saved account details for {DebtType} debt {DebtId}", debt.Type, debt.DebtId);
                    return true;
                }
                catch (SdkConnectionException ex) // no answer, or the answer was cut off: outcome unknown
                {
                    _logger.LogWarning("Saving details for debt {DebtId} got no answer (attempt {Attempt}): {Failure}",
                        debt.DebtId, attempt, ex.GetType().Name);
                    if (attempt < 2)
                    {
                        continue; // same values again: harmless if the first one landed
                    }
                    if (await LandedAsync(userId, debt, update))
                    {
                        return true;
                    }
                    throw SpinwheelErrors.FromSdk(ex, SaveAction);
                }
            }
        }, CancellationToken.None);

    /// <summary>One update call. Refusals become <see cref="DebtManagerException"/>; no-answer stays an SDK exception.</summary>
    private async Task WriteOnceAsync(string userId, Liability debt, DetailsUpdate u)
    {
        try
        {
            switch (debt.Type)
            {
                case DebtTypes.CreditCard:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdateCreditCard(new UpdateCreditCardOperationRequest
                            {
                                UserId = userId,
                                CreditCardId = debt.DebtId,
                                Body = new UpdateCreditCardRequest
                                {
                                    CardProfile = new UpdateCreditCardProfile
                                    {
                                        AccountNumber = u.AccountNumber,
                                        ExpirationDate = u.ExpiryMonth is null ? null : new UpdateCreditCardExpirationDate
                                        {
                                            Month = u.ExpiryMonth,
                                            Year = u.ExpiryYear!,
                                        },
                                    },
                                },
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdateCreditCardError> ex)
                    {
                        throw Refused("UpdateCreditCard", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;

                case DebtTypes.StudentLoan:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdateStudentLoan(new UpdateStudentLoanOperationRequest
                            {
                                UserId = userId,
                                StudentLoanId = debt.DebtId,
                                Body = new UpdateStudentLoanRequest
                                {
                                    AccountNumber = u.AccountNumber,
                                    Creditor = u.BillingAddress is null ? null : new CreditorBillingAddress { BillingAddress = u.BillingAddress },
                                },
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdateStudentLoanError> ex)
                    {
                        throw Refused("UpdateStudentLoan", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;

                case DebtTypes.AutoLoan:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest
                            {
                                UserId = userId,
                                AutoLoanId = debt.DebtId,
                                Body = LiabilityBody(u),
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdateAutoLoanError> ex)
                    {
                        throw Refused("UpdateAutoLoan", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;

                case DebtTypes.HomeLoan:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest
                            {
                                UserId = userId,
                                HomeLoanId = debt.DebtId,
                                Body = LiabilityBody(u),
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdateHomeLoanError> ex)
                    {
                        throw Refused("UpdateHomeLoan", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;

                case DebtTypes.PersonalLoan:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest
                            {
                                UserId = userId,
                                PersonalLoanId = debt.DebtId,
                                Body = LiabilityBody(u),
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdatePersonalLoanError> ex)
                    {
                        throw Refused("UpdatePersonalLoan", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;

                default:
                    try
                    {
                        await Bounded(async ct =>
                        {
                            await _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest
                            {
                                UserId = userId,
                                MiscellaneousLiabilityId = debt.DebtId,
                                Body = LiabilityBody(u),
                            }, cancellationToken: ct);
                            return true;
                        }, CancellationToken.None);
                    }
                    catch (ApiException<UpdateMiscellaneousLiabilityError> ex)
                    {
                        throw Refused("UpdateMiscellaneousLiability", ex.StatusCode, SpinwheelErrors.Describe(ex.Error), ex);
                    }
                    break;
            }
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            // Spinwheel accepted the update; only its answer could not be read. The details are saved.
            _logger.LogWarning("Spinwheel accepted details for debt {DebtId} but its answer did not match {Type}", debt.DebtId, ex.TargetType.Name);
        }
        catch (SdkConnectionException)
        {
            throw; // unknown outcome: settled by SaveAsync
        }
        catch (SdkException ex)
        {
            LogSdkFailure("Update" + debt.Type, ex);
            throw SpinwheelErrors.FromSdk(ex, SaveAction);
        }
    }

    private static UpdateLiabilityRequest LiabilityBody(DetailsUpdate u) => new()
    {
        // Validation guarantees an account number for these types: it is the only detail they take.
        LiabilityProfile = new LiabilityProfileRequest { AccountNumber = u.AccountNumber! },
    };

    private DebtManagerException Refused(string operation, HttpStatusCode status, string reason, Exception inner)
    {
        LogSpinwheelError(operation, status, reason);
        if (status == HttpStatusCode.NotFound)
        {
            return new DebtManagerException(404, $"Spinwheel does not know this debt: {reason}", inner);
        }
        return SpinwheelErrors.FromStatus(status, reason, SaveAction, inner);
    }

    /// <summary>Whether Spinwheel shows the submitted details on the debt (account last four, billing address).</summary>
    private async Task<bool> LandedAsync(string userId, Liability debt, DetailsUpdate u)
    {
        if (u.AccountNumber is null && u.BillingAddress is null)
        {
            return false; // a card expiry alone is not visible on the debt
        }
        try
        {
            var profile = await GetProfileAsync(userId, "check the saved details", CancellationToken.None);
            var current = FindDebt(profile, debt.DebtId);
            if (current is null)
            {
                return false;
            }
            if (u.AccountNumber is not null)
            {
                var lastFour = u.AccountNumber.Length >= 4 ? u.AccountNumber[^4..] : u.AccountNumber;
                if (current.AccountNumberLastFour is null || !current.AccountNumberLastFour.EndsWith(lastFour, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            if (u.BillingAddress is { } a)
            {
                var b = current.BillingAddress;
                if (b is null
                    || !string.Equals(b.AddressLine1?.Trim(), a.AddressLine1, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(b.City?.Trim(), a.City, StringComparison.OrdinalIgnoreCase)
                    || b.Zip is null || !b.Zip.StartsWith(a.Zip, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
        catch (DebtManagerException)
        {
            return false;
        }
    }
}
