using Acre.Notifications;

namespace Acre.Reviews;

internal enum PacketStep { None, Close, Invite, Update, Remind }

/// <summary>What a packet looks like to the mail planner.</summary>
internal sealed record PacketFacts(
    bool Fallback, DateTimeOffset OpenedAt, DateTimeOffset ChangedAt, DateTimeOffset? FirstMailAt, DateTimeOffset? LastMailAt,
    bool ReminderQueued, int Active, int Unannounced, bool MailPending, bool OccurrenceStillRouting,
    DateTimeOffset? RemindFrom);

/// <summary>
/// When a packet mails. The first mail waits until the packet has settled (and, up to a cap, until the rest of its
/// schedule occurrence has been routed); groups added later are announced in one follow-up at most once a day; owners
/// get one reminder; a packet with nothing active closes.
/// </summary>
internal static class PacketPlan
{
    public static PacketStep Next(PacketFacts p, DateTimeOffset now, TimeSpan settle)
    {
        if (p.Active == 0)
            return PacketStep.Close;
        if (p.MailPending)
            return PacketStep.None;
        if (p.Unannounced > 0)
        {
            if (p.FirstMailAt is null)
            {
                var cap = settle > MailPolicy.SettleCap ? settle : MailPolicy.SettleCap;
                if (now >= p.OpenedAt + settle && (!p.OccurrenceStillRouting || now >= p.OpenedAt + cap))
                    return PacketStep.Invite;
            }
            else if (now >= p.ChangedAt + settle && now >= (p.LastMailAt ?? p.FirstMailAt.Value) + MailPolicy.FollowUpInterval)
                return PacketStep.Update;
        }
        if (!p.Fallback && !p.ReminderQueued && p.RemindFrom is { } from && from <= now)
            return PacketStep.Remind;
        return PacketStep.None;
    }
}
