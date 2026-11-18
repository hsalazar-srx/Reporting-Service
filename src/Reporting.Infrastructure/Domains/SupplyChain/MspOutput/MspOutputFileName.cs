using System.Globalization;
using System.Text.RegularExpressions;

namespace Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

/// <summary>
/// The name of a file the legacy PHP MSP writes to its Output folder on SRXAPP03:
/// prefix + to date + from date + division + company + optional customer, e.g.
/// <c>MSP2027050320241103D100.xlsx</c> (MSPModel.php:300).
///
/// Both dates are arguments the caller passes to the run (MSPModel.php:34), not fixed in the PHP.
/// The scheduled D100 file of 10 Nov 2026 has from = run date minus two years and to = run date
/// plus twelve months; older files were other ranges. Nothing here depends on them: the sync picks
/// a file by its write date, division and company. A customer name marks an ad-hoc browser run,
/// not the scheduled daily run.
/// </summary>
public sealed partial record MspOutputFileName(
    string Prefix,
    DateOnly ToDate,
    DateOnly FromDate,
    string Division,
    string Company,
    string? Customer)
{
    /// <summary>Report type for each prefix (MSPModel.php:27).</summary>
    public static readonly IReadOnlyDictionary<string, string> Prefixes = new Dictionary<string, string>
    {
        ["MSP"] = "MSP Report",
        ["PRD"] = "Production Plan Detailed Report",
        ["PRS"] = "Production Plan Summary Report",
        ["RRS"] = "Revenue Report",
    };

    /// <summary>True for the scheduled run; false for an ad-hoc run for one customer.</summary>
    public bool IsDailyRun => Customer is null;

    private const int LongestRangeInMonths = 60;

    /// <summary>
    /// How many months past <paramref name="runDate"/> the run reaches, or null when the to date is not a whole number
    /// of months from it. The legacy mailer sets the to date as the run date plus <c>ToDateMonths</c> from its
    /// MailerConfig\*.conf (MSPMailer.php:75-83; live MSPMelb.conf read 2026-11-18: +12, edited 2026-11-10), and the
    /// range limits which MOs are in the file by their start date, so 6 months and 12 months give files with very
    /// different line counts (about 6,400 against 9,500 lines in Nov 2026). The count is how the Dashboard tells where
    /// the range changed.
    ///
    /// The date is worked out as PHP's strtotime does, which overflows rather than clamps at a month end (31 Aug plus
    /// 6 months is 3 Mar, not 28 Feb). A day either way is allowed: a run that crosses midnight carries the date it
    /// started on, the file's write date the day it finished.
    /// </summary>
    public int? MonthsAhead(DateOnly runDate)
    {
        for (var months = 1; months <= LongestRangeInMonths; months++)
        {
            var difference = ToDate.DayNumber - PhpAddMonths(runDate, months).DayNumber;
            if (Math.Abs(difference) <= 1) return months;
            if (difference < 0) return null;   // already past the to date: it is between two whole numbers of months
        }

        return null;
    }

    /// <summary>The same month and day <paramref name="months"/> on, with the days that do not exist spilling into the next month.</summary>
    private static DateOnly PhpAddMonths(DateOnly date, int months) =>
        new DateOnly(date.Year, date.Month, 1).AddMonths(months).AddDays(date.Day - 1);

    [GeneratedRegex(@"^(?<prefix>[A-Z]{3})(?<to>\d{8})(?<from>\d{8})(?<division>[A-Z])(?<company>\d{3})(?<customer>.*)\.xlsx$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>Parses a file name (with or without its folder). False when it isn't an MSP output name.</summary>
    public static bool TryParse(string fileName, out MspOutputFileName? result)
    {
        result = null;
        var match = Pattern().Match(Path.GetFileName(fileName));
        if (!match.Success)
            return false;

        var prefix = match.Groups["prefix"].Value.ToUpperInvariant();
        if (!Prefixes.ContainsKey(prefix))
            return false;

        if (!DateOnly.TryParseExact(match.Groups["to"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)
            || !DateOnly.TryParseExact(match.Groups["from"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            return false;

        var customer = match.Groups["customer"].Value.Trim();
        result = new MspOutputFileName(
            prefix, to, from,
            match.Groups["division"].Value.ToUpperInvariant(),
            match.Groups["company"].Value,
            customer.Length == 0 ? null : customer);
        return true;
    }
}
