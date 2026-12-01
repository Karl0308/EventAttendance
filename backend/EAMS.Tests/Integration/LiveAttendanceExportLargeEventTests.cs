using EAMS.Domain;
using EAMS.Infrastructure.Data;
using EAMS.Tests.Integration.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EAMS.Tests.Integration;

/// <summary>
/// AC4, "no data is lost during large exports", at the size that broke the event page (commit 0414904): a
/// closed all-campus event of <b>21,494</b> rows. The SPA's fixture for that incident lives in
/// <c>web-admin/test/liveAttendancePaging.test.tsx</c>; this is its server-side mirror, on SQL Server.
///
/// <para>
/// <b>Shaped like a real close.</b> Closing writes one <c>Absent</c>/<c>Import</c> row per un-tapped invitee,
/// every one with a null <c>CheckInAt</c> — so almost the whole file shares one sort key and only the
/// <c>Id</c> tiebreaker orders it. That is the block an offset walk overlaps and skips; a single query
/// must return each row exactly once.
/// </para>
///
/// <para>
/// Seeded set-based, the way <c>EventManifestPersonnelTests.InsertStudentsAsync</c> clones students: one
/// student written through EF, the rest copied from it in one <c>INSERT … SELECT</c>, then one attendance
/// row per student in another.
/// </para>
/// </summary>
[Collection(DatabaseCollection.Name)]
public class LiveAttendanceExportLargeEventTests : IntegrationTest
{
    public LiveAttendanceExportLargeEventTests(SqlServerFixture sql) : base(sql) { }

    /// <summary>The closed all-campus event's row count from the incident.</summary>
    private const int AllCampusRows = 21_494;

    /// <summary>How many of them tapped before the close; the rest are close-materialised absences.</summary>
    private const int Tapped = 500;

    [Fact]
    public async Task Export_of_a_closed_all_campus_event_holds_every_row_exactly_once()
    {
        Guid schoolId, eventId;
        await using (var db = NewDbContext())
        {
            var school = TestData.NewSchool("USA");
            db.Schools.Add(school);
            var ev = TestData.NewEvent(school.Id, EventStatus.Closed);
            db.Events.Add(ev);
            var seed = TestData.NewStudent(school.Id, "BULK-0");
            db.Students.Add(seed);
            await db.SaveChangesAsync();

            schoolId = school.Id;
            eventId = ev.Id;
            await InsertStudentsAsync(db, seed.Id, AllCampusRows - 1);
            await InsertAttendanceAsync(db, schoolId, eventId);
        }

        HashSet<string> expected;
        await using (var db = NewDbContext())
        {
            expected = (await db.Students.AsNoTracking()
                .Where(s => s.SchoolId == schoolId).Select(s => s.StudentNumber).ToListAsync()).ToHashSet();
            Assert.Equal(AllCampusRows, await db.AttendanceRecords.CountAsync(a => a.EventId == eventId));
        }

        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await SignedInClientAsync(factory, schoolId);

        var csv = await ExportCsv.GetAsync(client, $"/api/v1/attendance/export.csv?eventId={eventId}");
        var numbers = csv.Rows.Select(r => r[1]).ToList();

        Assert.Equal(AllCampusRows, numbers.Count);
        Assert.Equal(AllCampusRows, numbers.Distinct(StringComparer.Ordinal).Count());
        Assert.True(expected.SetEquals(numbers), "The file's ID numbers are not the event's students.");

        // The grid's order: every tapped row (newest first) before the null-check-in block.
        Assert.All(csv.Rows.Take(Tapped), r => Assert.NotEqual("", r[3]));
        Assert.All(csv.Rows.Skip(Tapped), r => Assert.Equal("", r[3]));
    }

    private static async Task InsertStudentsAsync(EamsDbContext db, Guid seedId, int count)
    {
        var entity = db.Model.FindEntityType(typeof(Student))!;
        var replaced = new[] { nameof(Student.Id), nameof(Student.StudentNumber), nameof(Student.Email) };
        var columns = string.Join(", ", entity.GetProperties()
            .Where(p => !replaced.Contains(p.Name, StringComparer.Ordinal) && !p.IsConcurrencyToken)
            .Select(p => $"[{p.Name}]"));

        var sql =
            $"""
            WITH n AS (
                SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO Students ([Id], [StudentNumber], [Email], {columns})
            SELECT NEWID(), CONCAT('BULK-', n.i), CONCAT('bulk', n.i, '@test.local'), {columns}
            FROM Students CROSS JOIN n
            WHERE Students.[Id] = '{seedId}';
            """;

        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    /// <summary>One close-materialised absence per student, then the first <see cref="Tapped"/> turned into taps.</summary>
    private static async Task InsertAttendanceAsync(EamsDbContext db, Guid schoolId, Guid eventId)
    {
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO AttendanceRecords ([Id], [SchoolId], [EventId], [StudentId], [Status], [CaptureMethod], [CreatedAt], [UpdatedAt])
            SELECT NEWID(), {schoolId}, {eventId}, s.[Id], {AttendanceStatus.Absent}, {CaptureMethod.Import}, SYSUTCDATETIME(), SYSUTCDATETIME()
            FROM Students s WHERE s.[SchoolId] = {schoolId};
            """);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH t AS (
                SELECT TOP ({Tapped}) a.*, ROW_NUMBER() OVER (ORDER BY a.[Id]) AS i
                FROM AttendanceRecords a WHERE a.[EventId] = {eventId}
            )
            UPDATE t SET [CheckInAt] = DATEADD(SECOND, i, {TestData.Now}),
                         [Status] = {AttendanceStatus.Present}, [CaptureMethod] = {CaptureMethod.Rfid};
            """);
    }
}
