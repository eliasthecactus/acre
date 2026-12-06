using System.Net.Mail;
using Acre.Data;
using Acre.Localization;

namespace Acre.Directory;

public enum OwnerStatus { Enabled, Disabled, Missing, Unverified }

public sealed record OwnerLookup(OwnerStatus Status, string? Address = null);

/// <summary>A failed provider read. Its message is an encoded <see cref="Msg"/> so stored diagnostics stay localizable.</summary>
public sealed class DirectoryFailure(Msg message) : Exception(message.Encode())
{
    public DirectoryFailure(string key, params object?[] args) : this(new Msg(key, args)) { }
}

internal interface IDirectoryConnector
{
    DirectoryKind Kind { get; }
    Task TestAsync(DirectorySource source, CancellationToken ct);
    Task<DirectoryInventory> ReadAsync(DirectorySource source, CancellationToken ct);
    Task<OwnerLookup> LookupOwnerAsync(DirectorySource source, string externalId, CancellationToken ct);
}

internal sealed record ObservedObject(string Id, ObjectKind Kind, string? Name, string? Address = null,
    bool? Enabled = null, bool HasMetadata = false, string? Language = null, bool Foreign = false, string? Sid = null);

internal sealed class GroupMembership
{
    public HashSet<string> Members { get; } = new(StringComparer.Ordinal);
    public string? Error { get; private set; }

    public void Incomplete(Msg error) => Error ??= error.Encode();
    public void Incomplete(string key, params object?[] args) => Incomplete(new Msg(key, args));
}

internal sealed class DirectoryInventory
{
    public Dictionary<string, ObservedObject> Objects { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, GroupMembership> Groups { get; } = new(StringComparer.Ordinal);
    public HashSet<ObjectKind> EnumeratedKinds { get; } = [];

    public void Observe(ObservedObject value)
    {
        if (!Objects.TryGetValue(value.Id, out var previous) || value.HasMetadata ||
            (previous.Kind == ObjectKind.Other && value.Kind != ObjectKind.Other))
            Objects[value.Id] = value;
    }
}

internal static class DirectoryAddress
{
    public static string? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var address = value.Trim();
        return MailAddress.TryCreate(address, out var parsed) && parsed.DisplayName.Length == 0 &&
            parsed.Address.Equals(address, StringComparison.Ordinal) ? parsed.Address : null;
    }

    public static OwnerLookup Owner(bool? enabled, string? address) => enabled switch
    {
        true => new(OwnerStatus.Enabled, Parse(address)),
        false => new(OwnerStatus.Disabled),
        null => new(OwnerStatus.Unverified)
    };
}
