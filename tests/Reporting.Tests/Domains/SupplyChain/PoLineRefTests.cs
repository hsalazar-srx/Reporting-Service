using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// MSP writes a PO line as PO.line.subline ("5305842.1.0"). About 2.4% of open PO lines have several
/// sub-lines, each with its own confirmed date (checked on MPLINE, 2026-11-09), so the live read must
/// use all three parts. Anything that is not exactly that form is treated as "no PO line", never guessed.
/// </summary>
public sealed class PoLineRefTests
{
    [Theory]
    [InlineData("5305842.1.0", "5305842", 1, 0)]
    [InlineData("5308890.1.2", "5308890", 1, 2)]
    [InlineData("  5308787.12.0 ", "5308787", 12, 0)]
    [InlineData("0000123.999.999", "0000123", 999, 999)]
    public void TryParse_ThreeParts_ReturnsTheRef(string text, string po, int line, int sub)
    {
        PoLineRef.TryParse(text, out var reference).Should().BeTrue();

        reference.Should().Be(new PoLineRef(po, line, sub));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("5305842")]            // no line
    [InlineData("5305842.1")]          // no sub-line: not guessed as 0
    [InlineData("5305842.1.0.9")]      // too many parts
    [InlineData("ABC1234.1.0")]        // PO is digits
    [InlineData("12345678.1.0")]       // MPLINE.IBPUNO is CHAR(7)
    [InlineData("5305842.-1.0")]
    [InlineData("5305842.1000.0")]     // IBPNLI is DECIMAL(3)
    [InlineData("5305842.1.1000")]     // IBPNLS is DECIMAL(3)
    [InlineData("5305842..0")]
    [InlineData("5305842.1.x")]
    public void TryParse_AnythingElse_ReturnsFalse(string? text) =>
        PoLineRef.TryParse(text, out _).Should().BeFalse();

    [Fact]
    public void ToString_RoundTripsTheMspForm() =>
        new PoLineRef("5305842", 1, 0).ToString().Should().Be("5305842.1.0");
}
