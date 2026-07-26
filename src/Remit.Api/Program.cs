using Remit.Api;
using Remit.Application.Abstractions;
using Remit.Application.Payments;
using Remit.Domain.Accounts;
using Remit.Domain.ValueObjects;
using Remit.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Remit")
    ?? throw new InvalidOperationException(
        "Connection string 'Remit' is not configured. Set ConnectionStrings__Remit " +
        "or add it with 'dotnet user-secrets set \"ConnectionStrings:Remit\" \"...\"'.");

builder.Services.AddRemitInfrastructure(connectionString);
builder.Services.AddScoped<RequestPaymentHandler>();

// The abstract clock. Injecting it rather than calling DateTimeOffset.UtcNow means
// tests can control time instead of waiting for it.
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<RemitExceptionHandler>();

var app = builder.Build();

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }))
    .WithSummary("Liveness probe.");

// Accounts are administrative setup rather than a business flow, so they are handled
// directly here instead of going through a use case handler.
app.MapPost("/accounts", async (
    CreateAccountRequest request,
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    CancellationToken cancellationToken) =>
{
    var account = Account.Open(request.Name, Currency.From(request.Currency), request.AllowsOverdraft);

    accounts.Add(account);
    await unitOfWork.SaveChangesAsync(cancellationToken);

    return Results.Created($"/accounts/{account.Id}", AccountResponse.From(account));
})
.WithSummary("Opens an account in a single currency.");

app.MapGet("/accounts", async (IAccountRepository accounts, CancellationToken cancellationToken) =>
{
    var all = await accounts.ListAsync(cancellationToken);

    return Results.Ok(all.Select(AccountResponse.From));
})
.WithSummary("Lists all accounts.");

app.MapPost("/payments", async (
    CreatePaymentRequest request,
    RequestPaymentHandler handler,
    CancellationToken cancellationToken) =>
{
    var result = await handler.HandleAsync(
        new RequestPaymentCommand(
            request.IdempotencyKey,
            request.SourceAccountId,
            request.DestinationAccountId,
            request.Amount,
            request.Currency),
        cancellationToken);

    var body = new PaymentAcceptedResponse(
        result.PaymentId,
        result.Status.ToString(),
        result.WasAlreadyRequested);

    var location = $"/payments/{result.PaymentId}";

    // 202 says "recorded, not yet done" — the ledger has not been touched at this
    // point. A replayed request returns 200 instead, so a client can distinguish
    // "accepted just now" from "you already sent this".
    return result.WasAlreadyRequested
        ? Results.Ok(body)
        : Results.Accepted(location, body);
})
.WithSummary("Requests a payment. Returns immediately; settlement happens asynchronously.");

app.MapGet("/payments/{id:guid}", async (
    Guid id,
    IPaymentRepository payments,
    CancellationToken cancellationToken) =>
{
    var payment = await payments.FindAsync(id, cancellationToken);

    return payment is null
        ? Results.NotFound()
        : Results.Ok(PaymentResponse.From(payment));
})
.WithSummary("Fetches a payment and its current status.");

app.MapPost("/payments/{id:guid}/reverse", async (
    Guid id,
    ReversePaymentRequest request,
    IPaymentRepository payments,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    CancellationToken cancellationToken) =>
{
    var payment = await payments.FindTrackedAsync(id, cancellationToken);

    if (payment is null)
    {
        return Results.NotFound();
    }

    // Only a settled payment can be reversed; the domain enforces this and throws
    // InvalidStateTransitionException otherwise, which the handler maps to 400. The
    // transition raises PaymentReversed, which the compensation consumer acts on to
    // post the reversing entries asynchronously.
    payment.MarkReversed(request.Reason, timeProvider.GetUtcNow());

    await unitOfWork.SaveChangesAsync(cancellationToken);

    return Results.Accepted(
        $"/payments/{payment.Id}",
        new PaymentAcceptedResponse(payment.Id, payment.Status.ToString(), AlreadyRequested: false));
})
.WithSummary("Reverses a settled payment. Compensating entries are posted asynchronously.");

await app.RunAsync();

/// <summary>Exposed so the integration tests can host the API in-process.</summary>
public partial class Program;
