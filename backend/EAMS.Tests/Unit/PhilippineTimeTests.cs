using EAMS.Api.Reports;
using Xunit;

namespace EAMS.Tests.Unit;

/// <summary>
/// <see cref="PhilippineTime"/>: a fixed UTC+08:00 so the export is deterministic on any host, pinned here
/// against the host's own time-zone database so a fixed offset cannot drift from the real zone unnoticed.
/// </summary>
public class PhilippineTimeTests
{
    [Theory]
    [InlineData("2026-12-01T00:15:03.0000000Z", "2026-12-01 08:15:03")]
    [InlineData("2026-11-30T23:45:03.7890000Z", "2026-12-01 07:45:03")] // crosses midnight; truncated, not rounded
    [InlineData("2026-12-31T16:00:00.0000000Z", "2027-01-01 00:00:00")] // crosses a year
    [InlineData("2026-06-15T04:00:00.0000000Z", "2026-06-15 12:00:00")] // mid-year: no daylight saving
    public void Format_writes_Manila_wall_clock_to_the_second(string utc, string expected)
    {
        var instant = DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.RoundtripKind);

        Assert.Equal(DateTimeKind.Utc, instant.Kind);
        Assert.Equal(expected, PhilippineTime.Format(instant));
    }

    /// <summary>EF reads <c>datetime2</c> as <c>Unspecified</c>; the system's rule is that it is UTC.</summary>
    [Fact]
    public void Format_reads_an_unspecified_value_as_UTC()
    {
        var unspecified = new DateTime(2026, 12, 1, 0, 15, 3, DateTimeKind.Unspecified);

        Assert.Equal("2026-12-01 08:15:03", PhilippineTime.Format(unspecified));
    }

    [Fact]
    public void Date_is_the_Manila_calendar_date()
    {
        Assert.Equal("2026-12-01", PhilippineTime.Date(new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("2026-11-30", PhilippineTime.Date(new DateTime(2026, 11, 30, 15, 59, 59, DateTimeKind.Utc)));
    }

    /// <summary>
    /// The constant against the time-zone database, every month for fifty years: if the Philippines ever
    /// adopted daylight saving or moved its offset, this goes red instead of every export skewing quietly.
    /// <b>Fails, rather than skips, when the host cannot resolve the zone</b> — a skipped pin is no pin.
    /// </summary>
    [Fact]
    public void The_fixed_offset_agrees_with_the_time_zone_database_for_Manila()
    {
        Assert.True(
            TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Manila", out var manila),
            "This host cannot resolve 'Asia/Manila' (no ICU / tz database), so the PhilippineTime offset " +
            "cannot be checked here. The export itself does not need the lookup; this test does.");

        for (var at = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
             at < new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
             at = at.AddMonths(1))
        {
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(at, manila), PhilippineTime.FromUtc(at));
        }
    }
}
