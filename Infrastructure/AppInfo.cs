using System.Reflection;

namespace Acre.Infrastructure;

/// <summary>The running release, as the image build stamps it (ACRE_VERSION); local builds report a development version.</summary>
public static class AppInfo
{
    public static readonly string Version = Read();

    /// <summary>A release version such as 0.6.1, not a development or local build.</summary>
    public static bool IsRelease => !Version.EndsWith("-dev", StringComparison.Ordinal);

    public static string ReleaseUrl => $"https://github.com/eliasthecactus/acre/releases/tag/v{Version}";

    private static string Read()
    {
        var value = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev";
        // The SDK appends "+<commit>" to the informational version.
        var plus = value.IndexOf('+');
        return plus < 0 ? value : value[..plus];
    }
}
