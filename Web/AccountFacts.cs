using Acre.Data;
using Acre.Localization;
using Acre.Reviews;

namespace Acre.Web;

/// <summary>What is known about an account, for the pages of administrators and reviewers.</summary>
/// <param name="SignInsRead">Whether the source gives sign-in dates; without them, a missing date means nothing.</param>
/// <param name="Matched">For an application account: whether Acre looked for its directory account.</param>
public sealed record AccountFacts(DirectoryKind Kind, string? Login, bool? Enabled, bool Missing, DateTimeOffset? LastSignInAt,
    bool SignInsRead, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Address = null, bool Matched = false, SnapshotPerson? Person = null)
{
    public static AccountFacts Of(SnapshotAccount account, bool missing = false) => new(account.SourceKind, account.Login, account.Enabled, missing,
        account.LastSignInAt, account.SignInsRead, account.CreatedAt, account.ExpiresAt, account.Address, account.Matched, account.Person);
}

/// <summary>Reviews of accounts ask whether the account is still needed, so their results read differently.</summary>
public static class AccountReviews
{
    public static string State(this Ui ui, ReviewState state, bool account) => (account, state) switch
    {
        (true, ReviewState.Approved) => ui.T("account.needed"),
        (true, ReviewState.IssueReported) => ui.T("account.unneeded"),
        _ => ui.Enum(state)
    };

    public static string Choice(this Ui ui, ReviewDecision choice, bool account) =>
        !account ? ui.Enum(choice) : ui.T(choice == ReviewDecision.Approve ? "account.needed" : "account.unneeded");
}
