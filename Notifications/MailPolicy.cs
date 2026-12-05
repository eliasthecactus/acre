namespace Acre.Notifications;

/// <summary>
/// Operator switches for outgoing mail. <c>Acre:PauseMail</c> (environment <c>Acre__PauseMail=true</c>) stops all sending
/// regardless of the database, for starting a container safely. <c>Acre:MailSettleMinutes</c> is how long a new packet
/// waits for the rest of its schedule occurrence before its mail goes out.
/// </summary>
public sealed class MailPolicy(IConfiguration configuration)
{
    public static readonly TimeSpan SettleCap = TimeSpan.FromHours(2);
    public static readonly TimeSpan FollowUpInterval = TimeSpan.FromHours(24);

    public bool ForcedPause => configuration.GetValue<bool>("Acre:PauseMail");
    public TimeSpan Settle => TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Acre:MailSettleMinutes", 15), 0, 120));
}
