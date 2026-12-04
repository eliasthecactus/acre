using Acre.Data;

namespace Acre.Audit;

/// <summary>
/// Append-only history of security-relevant changes, review decisions and delivery outcomes.
/// The database rejects updates to audit rows; retention is the only deletion.
/// </summary>
public sealed class AuditLog(AcreDb db, TimeProvider time)
{
    public void Record(string actor, string action, string target, string outcome = "ok") => db.Audit.Add(new AuditEvent
    {
        At = time.GetUtcNow(), Actor = actor, Action = action, Target = target, Outcome = outcome
    });
}
