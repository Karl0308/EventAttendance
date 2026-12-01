using System.Globalization;
using EAMS.Domain;

namespace EAMS.Api.Reports;

/// <summary>
/// Philippine Standard Time for the Live Attendance exports (JJ D2, 2026-12-01): the file shows the times
/// the screen shows, with the date added, and every time heading names the zone.
///
/// <para>
/// <b>A fixed UTC+08:00, not a time-zone lookup.</b> <see cref="EventReportCsv"/> stayed on UTC because
/// resolving the IANA id <c>Asia/Manila</c> on the Windows host goes through ICU, and a host without it
/// throws <see cref="TimeZoneNotFoundException"/> or — worse — a lookup that falls back to another zone
/// would print plausible wrong times. The Philippines has kept UTC+8 with no daylight saving since 1978,
/// so adding eight hours is exactly the conversion, and it needs nothing from the host: it gives the same
/// answer on the deployment VM, a dev machine and CI. <c>PhilippineTimeTests</c> pins the constant
/// against the time-zone database where one is present, so a future rule change turns a test red rather
/// than silently skewing files.
/// </para>
///
/// <para>
/// <b>Philippine time, not the school's <c>TimeZone</c>.</b> The headings say <c>PHT</c>; reading the
/// zone from <c>Schools.TimeZone</c> would make a heading that can lie. A non-Philippine tenant is a
/// change to this type and its headings together.
/// </para>
///
/// <para>
/// Stored values are UTC (<see cref="UtcTime"/>). A value whose kind is <c>Unspecified</c> — what EF reads
/// from <c>datetime2</c> — is taken as UTC, the rule every other read in the system follows.
/// </para>
/// </summary>
internal static class PhilippineTime
{
    /// <summary>Philippine Standard Time's offset from UTC. No daylight saving.</summary>
    internal static readonly TimeSpan UtcOffset = TimeSpan.FromHours(8);

    /// <summary>The zone's name as the column headings print it: <c>Check-in (PHT)</c>.</summary>
    internal const string Abbreviation = "PHT";

    /// <summary>Date and time to the second, no zone suffix — the heading carries the zone.</summary>
    internal const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>The wall-clock time in Manila at the UTC instant <paramref name="utc"/>.</summary>
    internal static DateTime FromUtc(DateTime utc) =>
        DateTime.SpecifyKind(UtcTime.Normalize(utc) + UtcOffset, DateTimeKind.Unspecified);

    /// <summary><paramref name="utc"/> written in Manila time, e.g. <c>2026-12-01 08:15:03</c>. Truncated, not rounded.</summary>
    internal static string Format(DateTime utc) =>
        FromUtc(utc).ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>The calendar date in Manila at <paramref name="utc"/>, for file names: <c>2026-12-01</c>.</summary>
    internal static string Date(DateTime utc) =>
        FromUtc(utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A column heading naming the zone: <c>Heading("Check-in")</c> is <c>Check-in (PHT)</c>.</summary>
    internal static string Heading(string label) => $"{label} ({Abbreviation})";
}
