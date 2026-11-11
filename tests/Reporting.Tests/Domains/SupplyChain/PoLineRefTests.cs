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
    [InlineData("J123456.1.0", "J123456", 1, 0)]       // letter-prefixed POs exist on open lines (MPLINE, 2026-11-10)
    [InlineData("P004321.2.1", "P004321", 2, 1)]
    [InlineData("J11305.1.0", "J11305", 1, 0)]         // shorter than 7: MOVEX stores these right-justified
    [InlineData("  H11305.3.0 ", "H11305", 3, 0)]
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
    [InlineData("j123456.1.0")]        // MOVEX holds POs in capitals: lower case is not guessed into upper
    [InlineData("J11 305.1.0")]        // letters and digits only
    [InlineData("J11-305.1.0")]
    [InlineData("12345678.1.0")]       // MPLINE.IBPUNO is CHAR(7)
    [InlineData("J1234567.1.0")]       // 8 characters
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
