using Acre.Localization;

namespace Acre.Infrastructure;

/// <summary>A rejected request that the user can correct; pages show its message in the reader's language.</summary>
public sealed class UserError(Msg message) : Exception(message.Encode())
{
    public UserError(string key, params object?[] args) : this(new Msg(key, args)) { }
    public Msg Text { get; } = message;
}
