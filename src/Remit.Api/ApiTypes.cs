using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Remit.Application.Abstractions;
using Remit.Domain.Accounts;
using Remit.Domain.Common;
using Remit.Domain.Payments;

namespace Remit.Api;

/// <param name="AllowsOverdraft">
/// Reserved for funding accounts. Money entering the system must originate from an
/// account permitted to run negative, otherwise no first payment is ever possible.
/// </param>
public sealed record CreateAccountRequest(string Name, string Currency, bool AllowsOverdraft = false);

public sealed record AccountResponse(Guid Id, string Name, string Currency, bool AllowsOverdraft)
{
    public static AccountResponse From(Account account) =>
        new(account.Id, account.Name, account.Currency.Code, account.AllowsOverdraft);
}

public sealed record CreatePaymentRequest(
    string IdempotencyKey,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency);

/// <param name="AlreadyRequested">
/// True when this request replayed an earlier one rather than creating a payment.
/// </param>
public sealed record PaymentAcceptedResponse(Guid Id, string Status, bool AlreadyRequested);

public sealed record ReversePaymentRequest(string Reason);

public sealed record PaymentResponse(
    Guid Id,
    string IdempotencyKey,
    string Status,
    decimal Amount,
    string Currency,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PaymentResponse From(Payment payment) =>
        new(payment.Id,
            payment.IdempotencyKey,
            payment.Status.ToString(),
            payment.Amount,
            payment.Currency.Code,
            payment.SourceAccountId,
            payment.DestinationAccountId,
            payment.FailureReason,
            payment.CreatedAt,
            payment.UpdatedAt);
}

/// <summary>
/// Turns the exceptions the lower layers throw into HTTP responses.
///
/// Doing this in one place is what lets the use cases and the domain throw
/// meaningful exceptions without either of them knowing what a status code is.
/// Anything not listed here is deliberately left to the framework, which returns
/// 500 without leaking internals.
/// </summary>
internal sealed class RemitExceptionHandler(IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title) = exception switch
        {
            AccountNotFoundException => (StatusCodes.Status404NotFound, "Account not found"),

            // Every broken business rule surfaces as one of these.
            DomainException => (StatusCodes.Status400BadRequest, "Request violates a business rule"),

            ConcurrencyConflictException => (StatusCodes.Status409Conflict, "Conflicting concurrent update"),

            _ => (0, string.Empty),
        };

        if (statusCode == 0)
        {
            return false;
        }

        httpContext.Response.StatusCode = statusCode;

        return await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = statusCode,
                Title = title,
                Detail = exception.Message,
            },
        }).ConfigureAwait(false);
    }
}
