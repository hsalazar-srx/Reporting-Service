using System.Reflection;
using FluentAssertions;
using Reporting.Api;
using Xunit;

namespace Reporting.Tests.Api;

/// <summary>
/// The build this service runs, as health reports it: the version and the commit it was built from, so a person can
/// tell which build answered and spot a portal and a service deployed from different commits.
/// </summary>
public sealed class BuildVersionTests
{
    [Theory]
    [InlineData("1.0.0+d75b8cb24725281badaa669d06583e28ed308ffc", "1.0.0+d75b8cb")]
    [InlineData("1.2.3+abc", "1.2.3+abc")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData(" 2.0.0+0123456789 ", "2.0.0+0123456")]
    public void Short_KeepsTheVersion_AndSevenCharactersOfTheCommit(string informational, string expected) =>
        BuildVersion.Short(informational).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Short_WithNothingStamped_IsUnknown(string? informational) =>
        BuildVersion.Short(informational).Should().Be("unknown");

    [Fact]
    public void Current_IsThisBuildsStampedVersion_Shortened()
    {
        var stamped = typeof(BuildVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        BuildVersion.Current.Should().Be(BuildVersion.Short(stamped));
        BuildVersion.Current.Should().NotBe("unknown");
    }
}
