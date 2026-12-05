using Acre.Reviews;
using Xunit;

namespace Acre.Tests;

public sealed class PacketPlanTests
{
    private static readonly DateTimeOffset Opened = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(15);

    private static PacketFacts Fresh(int active = 3, int unannounced = 3) =>
        new(false, Opened, Opened, null, null, false, active, unannounced, false, false, null);

    [Fact]
    public void First_mail_waits_until_the_packet_settled()
    {
        Assert.Equal(PacketStep.None, PacketPlan.Next(Fresh(), Opened.AddMinutes(10), Settle));
        Assert.Equal(PacketStep.Invite, PacketPlan.Next(Fresh(), Opened.AddMinutes(15), Settle));
    }

    [Fact]
    public void First_mail_waits_for_the_rest_of_the_occurrence_up_to_a_cap()
    {
        var routing = Fresh() with { OccurrenceStillRouting = true };
        Assert.Equal(PacketStep.None, PacketPlan.Next(routing, Opened.AddMinutes(90), Settle));
        Assert.Equal(PacketStep.Invite, PacketPlan.Next(routing, Opened.AddHours(2), Settle));
    }

    [Fact]
    public void Nothing_is_queued_while_a_mail_is_pending()
    {
        Assert.Equal(PacketStep.None, PacketPlan.Next(Fresh() with { MailPending = true }, Opened.AddDays(3), Settle));
    }

    [Fact]
    public void Additions_wait_a_day_after_the_last_mail()
    {
        var mailed = Fresh(unannounced: 2) with { FirstMailAt = Opened, LastMailAt = Opened, ChangedAt = Opened.AddHours(1) };
        Assert.Equal(PacketStep.None, PacketPlan.Next(mailed, Opened.AddHours(23), Settle));
        Assert.Equal(PacketStep.Update, PacketPlan.Next(mailed, Opened.AddHours(24), Settle));
        var stillChanging = mailed with { ChangedAt = Opened.AddHours(24).AddMinutes(-5) };
        Assert.Equal(PacketStep.None, PacketPlan.Next(stillChanging, Opened.AddHours(24), Settle));
    }

    [Fact]
    public void Owners_get_one_reminder_the_fallback_none()
    {
        var announced = Fresh(unannounced: 0) with { FirstMailAt = Opened, LastMailAt = Opened, RemindFrom = Opened.AddDays(5) };
        Assert.Equal(PacketStep.None, PacketPlan.Next(announced, Opened.AddDays(4), Settle));
        Assert.Equal(PacketStep.Remind, PacketPlan.Next(announced, Opened.AddDays(5), Settle));
        Assert.Equal(PacketStep.None, PacketPlan.Next(announced with { ReminderQueued = true }, Opened.AddDays(6), Settle));
        Assert.Equal(PacketStep.None, PacketPlan.Next(announced with { Fallback = true }, Opened.AddDays(6), Settle));
    }

    [Fact]
    public void An_empty_packet_closes()
    {
        Assert.Equal(PacketStep.Close, PacketPlan.Next(Fresh(active: 0, unannounced: 0), Opened, Settle));
    }
}
