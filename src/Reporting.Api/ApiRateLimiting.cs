using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Api;

/// <summary>
/// The request budget, from the <c>RateLimiting</c> section.
/// </summary>
/// <param name="PermitLimit">Requests per window for everything except the Workbench, all callers together.</param>
/// <param name="Window">The length of a window.</param>
/// <param name="QueueLimit">Requests that may wait for the next window instead of being refused.</param>
/// <param name="WorkbenchPermitLimit">Requests per window for each signed-in person using the Workbench.</param>
public sealed record ApiRateLimitSettings(int PermitLimit, TimeSpan Window, int QueueLimit, int WorkbenchPermitLimit)
{
    public static ApiRateLimitSettings From(IConfiguration configuration) => new(
        configuration.GetValue("RateLimiting:PermitLimit", 60),
        TimeSpan.FromSeconds(configuration.GetValue("RateLimiting:WindowSeconds", 60)),
        configuration.GetValue("RateLimiting:QueueLimit", 0),
        configuration.GetValue("RateLimiting:WorkbenchPermitLimit", 300));
}

/// <summary>
/// How many requests the API accepts. SM-Portal is the only caller, so a budget counted over all requests is a budget
/// shared by every person using the portal: one Excel download from the Workbench (a request per 100 lines) used up
/// the whole minute for everyone, and a bulk edit (a request per line) did the same.
///
/// So the Workbench is counted per person (the signed-in name SM-Portal sends in <c>X-SC-User</c>, which only it can
/// set): each person has their own budget and cannot use up anyone else's. Everything else keeps the one general
/// budget it had. A refused request says how long to wait, in <c>Retry-After</c>.
/// </summary>
public static class ApiRateLimiting
{
    public const string PolicyName = "api";

    private const string WorkbenchPath = "/api/v1/supplychain/workbench";
    private const string UnnamedPerson = "anonymous";

    /// <summary>Which budget this request is counted against, and how big it is.</summary>
    public static RateLimitPartition<string> PartitionFor(HttpContext context, ApiRateLimitSettings settings)
    {
        if (context.Request.Path.StartsWithSegments(WorkbenchPath, StringComparison.OrdinalIgnoreCase))
        {
            var person = context.Request.Headers[SupplyChainCaller.UserHeader].ToString().Trim().ToLowerInvariant();
            return RateLimitPartition.GetFixedWindowLimiter(
                $"workbench:{(person.Length == 0 ? UnnamedPerson : person)}",
                _ => Options(settings.WorkbenchPermitLimit, settings));
        }

        return RateLimitPartition.GetFixedWindowLimiter("general", _ => Options(settings.PermitLimit, settings));
    }

    /// <summary>Whole seconds until the budget has room again, or null if the request was let through.</summary>
    public static string? RetryAfterSeconds(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan wait)
            ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture)
            : null;

    public static void Configure(RateLimiterOptions options, ApiRateLimitSettings settings)
    {
        options.AddPolicy(PolicyName, context => PartitionFor(context, settings));
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, cancellationToken) =>
        {
            var retryAfter = RetryAfterSeconds(context.Lease);
            if (retryAfter is not null) context.HttpContext.Response.Headers.RetryAfter = retryAfter;

            context.HttpContext.Response.ContentType = "application/json";
            await context.HttpContext.Response.WriteAsJsonAsync(new
            {
                code = "RATE_LIMIT_EXCEEDED",
                message = retryAfter is null
                    ? "Too many requests. Please try again shortly."
                    : $"Too many requests. Please retry after {retryAfter} seconds.",
                correlationId = context.HttpContext.TraceIdentifier,
                timestamp = DateTime.UtcNow,
            }, cancellationToken);
        };
    }

    private static FixedWindowRateLimiterOptions Options(int permitLimit, ApiRateLimitSettings settings) => new()
    {
        PermitLimit = permitLimit,
        Window = settings.Window,
        QueueLimit = settings.QueueLimit,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    };
}
