using System.Reflection;

namespace Reporting.Api;

/// <summary>
/// The build this service runs: the version and the commit it was built from ("1.0.0+d75b8cb"), read from the
/// informational version the .NET SDK stamps on the assembly. Reported by health, so the portal can show which build
/// answered and a portal and a service deployed from different commits can be spotted.
/// </summary>
public static class BuildVersion
{
    private const int CommitLength = 7;

    public static string Current { get; } = Short(
        typeof(BuildVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>"1.0.0+&lt;full commit&gt;" as "1.0.0+&lt;7 characters&gt;"; "unknown" when nothing was stamped.</summary>
    public static string Short(string? informational)
    {
        var text = informational?.Trim();
        if (string.IsNullOrEmpty(text)) return "unknown";
        var plus = text.IndexOf('+');
        if (plus < 0 || text.Length - plus - 1 <= CommitLength) return text;
        return text[..(plus + 1 + CommitLength)];
    }
}
