using Acre.Data;

namespace Acre.Audit;

/// <summary>
/// Append-only history of security-relevant changes, review decisions and delivery outcomes.
/// The database rejects updates to audit rows; retention is the only deletion.
/// </summary>
public sealed class AuditLog(AcreDb db, TimeProvider time)
{
    /// <summary>The actor of a rejected sign-in: nobody is signed in, so the event names the account only as its target.</summary>
    public const string Anonymous = "anonymous";

    public void Record(string actor, string action, string target, string outcome = "ok", string? clientIp = null) => db.Audit.Add(new AuditEvent
    {
        At = time.GetUtcNow(), Actor = actor, Action = action, Target = target, Outcome = outcome, ClientIp = clientIp
    });
}
