namespace Remit.Domain.Common;

/// <summary>
/// Base for every rule the domain enforces. Catching this type lets the API layer
/// map broken business rules to 4xx responses without catching genuine bugs.
/// </summary>
public abstract class DomainException(string message) : Exception(message);

/// <summary>Thrown when two amounts in different currencies are combined or compared.</summary>
public sealed class CurrencyMismatchException(string message) : DomainException(message);

/// <summary>Thrown when an account lacks the balance to cover a payment.</summary>
public sealed class InsufficientFundsException(string message) : DomainException(message);

/// <summary>Thrown when a set of ledger entries does not sum to zero within a currency.</summary>
public sealed class LedgerNotBalancedException(string message) : DomainException(message);

/// <summary>Thrown when a payment is moved to a status it cannot legally reach.</summary>
public sealed class InvalidStateTransitionException(string message) : DomainException(message);

/// <summary>Thrown when a value fails its construction rules.</summary>
public sealed class InvalidValueException(string message) : DomainException(message);
