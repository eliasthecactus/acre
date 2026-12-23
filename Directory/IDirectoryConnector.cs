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

/// <param name="CopyOf">For an application group synchronized from AD: the AD group's object GUID.</param>
/// <param name="Login">A user's sign-in name, used to match application accounts to directory users.</param>
/// <param name="Facet">What an application "group" stands for (see <see cref="Facets"/>).</param>
/// <param name="Detail">An encoded message describing the group's scope.</param>
internal sealed record ObservedObject(string Id, ObjectKind Kind, string? Name, string? Address = null,
    bool? Enabled = null, bool HasMetadata = false, string? Language = null, bool Foreign = false, string? Sid = null,
    string? CopyOf = null, string? Login = null, string? Facet = null, string? Detail = null, string? GivenName = null, string? Surname = null,
    DateTimeOffset? LastSignInAt = null, DateTimeOffset? CreatedAt = null, DateTimeOffset? ExpiresAt = null);

/// <summary>The kinds of reviewable access an application source publishes as groups.</summary>
public static class Facets
{
    public const string Role = "role";
    public const string Group = "group";
    public const string Class = "class";
    public const string Folder = "folder";
    public const string Secret = "secret";
    public const string Permission = "permission";
    public static readonly string[] All = [Role, Group, Class, Folder, Secret, Permission];
}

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

    /// <summary>Whether users without <see cref="ObservedObject.LastSignInAt"/> are known to have no recorded sign-in.</summary>
    public bool SignInsRead { get; set; }

    /// <summary>Why sign-in dates that should be read were not; the dates of the last read stay.</summary>
    public Msg? SignInError { get; set; }

    /// <summary>
    /// Scopes, as external id prefixes, whose groups could not be read this time (one folder's permissions, one
    /// repository). Groups known under them are not gone: they stay, blocked, instead of counting as removed.
    /// </summary>
    public Dictionary<string, string> Unread { get; } = new(StringComparer.Ordinal);

    public void MarkUnread(string prefix, Msg error) => Unread.TryAdd(prefix, error.Encode());

    /// <summary>Why the group with this external id was not read, if it lies in an unread scope.</summary>
    public string? UnreadError(string externalId)
    {
        foreach (var (prefix, error) in Unread)
            if (externalId.StartsWith(prefix, StringComparison.Ordinal))
                return error;
        return null;
    }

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
