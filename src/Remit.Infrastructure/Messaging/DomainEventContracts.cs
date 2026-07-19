using System.Text.Json;
using Remit.Domain.Common;
using Remit.Domain.Payments.Events;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// Translates between domain events and the (type name, JSON) pair stored in the outbox.
///
/// The mapping is written out by hand rather than derived from
/// <c>Type.AssemblyQualifiedName</c>. Assembly-qualified names bake the namespace
/// and assembly into every stored row, so renaming a class or moving it to another
/// project would orphan every message already sitting in the outbox. An explicit
/// table means the wire contract only changes when someone deliberately changes it.
/// </summary>
public static class DomainEventContracts
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, Type> TypesByName = new(StringComparer.Ordinal)
    {
        [nameof(PaymentRequested)] = typeof(PaymentRequested),
        [nameof(PaymentSettled)] = typeof(PaymentSettled),
        [nameof(PaymentFailed)] = typeof(PaymentFailed),
        [nameof(PaymentReversed)] = typeof(PaymentReversed),
    };

    private static readonly Dictionary<Type, string> NamesByType =
        TypesByName.ToDictionary(pair => pair.Value, pair => pair.Key);

    /// <summary>The contract name stored in the outbox, e.g. "PaymentRequested".</summary>
    public static string NameOf(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);

        if (!NamesByType.TryGetValue(domainEvent.GetType(), out var name))
        {
            throw new InvalidOperationException(
                $"Domain event {domainEvent.GetType().Name} has no registered contract name. " +
                $"Add it to {nameof(DomainEventContracts)} so it can be published.");
        }

        return name;
    }

    public static string Serialize(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);

        return JsonSerializer.Serialize(domainEvent, domainEvent.GetType(), SerializerOptions);
    }

    /// <summary>Rebuilds a typed event from what the broker delivered.</summary>
    public static IDomainEvent Deserialize(string typeName, string payload)
    {
        if (!TypesByName.TryGetValue(typeName, out var type))
        {
            throw new InvalidOperationException(
                $"Received a message of unknown type '{typeName}'. " +
                $"Either it predates a contract change or {nameof(DomainEventContracts)} is out of date.");
        }

        return JsonSerializer.Deserialize(payload, type, SerializerOptions) as IDomainEvent
            ?? throw new InvalidOperationException($"Payload for '{typeName}' deserialised to null.");
    }
}
