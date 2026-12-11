using System.Reflection;

namespace GlideWidget;

/// <summary>The app's version, from &lt;Version&gt; in the project file.</summary>
internal static class AppInfo
{
    // The build adds "+<commit>" to the informational version: kept for the log, not shown.
    public static string FullVersion { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static string Version { get; } = FullVersion.Split('+')[0];
}
