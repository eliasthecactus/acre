using Acre.Data;

namespace Acre.Web;

/// <summary>Badge colours for states, so the same state looks the same on every page.</summary>
public static class Tone
{
    public static string Of(ReviewState state) => state switch
    {
        ReviewState.Open => "blue",
        ReviewState.Blocked => "orange",
        ReviewState.Approved => "green",
        ReviewState.IssueReported => "red",
        ReviewState.Expired => "yellow",
        _ => "secondary"
    };

    public static string Of(JobState state) => state switch
    {
        JobState.Pending => "blue",
        JobState.Accepted => "green",
        JobState.Failed => "red",
        _ => "secondary"
    };

    /// <summary>Colour for a source status resource key (see IntegrationSummary.Status).</summary>
    public static string OfSource(string status) => status switch
    {
        "source.status.connected" => "green",
        "source.status.coverage" => "yellow",
        "source.status.failed" => "red",
        "source.status.awaiting" or "source.status.running" or "source.status.queued" => "blue",
        _ => "secondary"
    };

    public static string Badge(string tone) => $"badge bg-{tone}-lt";
}

/// <summary>The icon of each kind of source, the same on every page.</summary>
public static class SourceIcons
{
    public static string For(Acre.Data.DirectoryKind kind) => kind switch
    {
        Acre.Data.DirectoryKind.Entra => "cloud",
        Acre.Data.DirectoryKind.Abacus => "database",
        Acre.Data.DirectoryKind.Delinea => "key",
        Acre.Data.DirectoryKind.DVelop => "file-text",
        _ => "server"
    };
}
