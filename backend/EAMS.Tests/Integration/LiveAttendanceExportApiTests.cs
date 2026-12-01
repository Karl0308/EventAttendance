using System.Globalization;
using System.Net;
using System.Text.Json;
using EAMS.Api.Reports;
using EAMS.Application.Abstractions;
using EAMS.Application.Dtos;
using EAMS.Domain;
using EAMS.Tests.Integration.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EAMS.Tests.Integration;

/// <summary>
/// <c>GET /attendance/export.csv</c> — the Live Attendance grid as a file (EventsModuleEnhancement Task 1).
///
/// <para>
/// <b>Parity is asserted against <c>GET /attendance</c> itself, not against a hand-written expectation.</b>
/// AC2 is "the file matches the screen", and the screen is that route: for every filter the file's rows
/// must be the list's rows, in the list's order, cell for cell. A filter forked between the two routes
/// goes red here.
/// </para>
///
/// <para>
/// Every arrange carries a student with no attendance row, another school's row on its own event, and a
/// personnel row, so a filter that joined from students, leaked a tenant, or ignored the population would
/// produce an extra row rather than pass.
/// </para>
/// </summary>
[Collection(DatabaseCollection.Name)]
public class LiveAttendanceExportApiTests : IntegrationTest
{
    public LiveAttendanceExportApiTests(SqlServerFixture sql) : base(sql) { }

    private const string ListRoute = "/api/v1/attendance";
    private const string ExportRoute = "/api/v1/attendance/export.csv";

    /// <summary>23:30 UTC on 30 November is 07:30 on 1 December in Manila: the file name's date must be the 1st.</summary>
    private static readonly DateTime EventStart = new(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc);

    /// <summary>A check-in with milliseconds, crossing midnight in Manila: written <c>2026-12-01 07:45:03</c>.</summary>
    private static readonly DateTime MariaCheckIn = new(2026, 11, 30, 23, 45, 3, 789, DateTimeKind.Utc);

    private const string MariaCard = "0012503326";
    private const string FormulaFirstName = "=HYPERLINK(\"http://x\")";

    private sealed record World(Guid SchoolId, Guid EventId, Guid OtherSchoolEventId);

    private async Task<World> ArrangeAsync(string attendanceMode = AttendanceMode.Single)
    {
        await using var db = NewDbContext();

        var school = TestData.NewSchool("USA");
        db.Schools.Add(school);
        var ev = TestData.NewEvent(school.Id, EventStatus.Open, attendanceMode, 15, EventStart);
        db.Events.Add(ev);

        var maria = TestData.NewStudent(school.Id, "2023-0001", "Maria", "Reyes", "Santos");
        var juan = TestData.NewStudent(school.Id, "2023-0002", "Juan", null, "Dela Cruz");
        var formula = TestData.NewStudent(school.Id, "2024-0100", FormulaFirstName, null, "Reyes");
        var absent = TestData.NewStudent(school.Id, "2024-0200", "Ana", null, "Lim");
        var neverCame = TestData.NewStudent(school.Id, "2023-0009", "Maria", null, "Dela Cruz");
        db.Students.AddRange(maria, juan, formula, absent, neverCame);

        var mariaCard = TestData.NewCard(school.Id, maria.Id, MariaCard);
        var juanCard = TestData.NewCard(school.Id, juan.Id, "04A7B8C9");
        db.RfidCards.AddRange(mariaCard, juanCard);

        var rizal = TestData.NewPersonnel(school.Id, "EMP-0001", "Jose", "P", "Rizal");
        var bonifacio = TestData.NewPersonnel(school.Id, "EMP-0002", "Andres", null, "Bonifacio");
        db.Personnel.AddRange(rizal, bonifacio);

        db.AttendanceRecords.AddRange(
            Row(school.Id, ev.Id, maria.Id, null, MariaCheckIn, AttendanceStatus.Present, CaptureMethod.Rfid,
                mariaCard.Id, checkOut: MariaCheckIn.AddHours(2)),
            Row(school.Id, ev.Id, juan.Id, null, EventStart.AddMinutes(20), AttendanceStatus.Late, CaptureMethod.Rfid,
                juanCard.Id),
            Row(school.Id, ev.Id, formula.Id, null, EventStart.AddMinutes(5), AttendanceStatus.Present,
                CaptureMethod.Manual, null),
            Row(school.Id, ev.Id, absent.Id, null, null, AttendanceStatus.Absent, CaptureMethod.Import, null),
            Row(school.Id, ev.Id, null, rizal.Id, EventStart.AddMinutes(1), AttendanceStatus.Present,
                CaptureMethod.Manual, null),
            Row(school.Id, ev.Id, null, bonifacio.Id, EventStart.AddMinutes(25), AttendanceStatus.Late,
                CaptureMethod.Manual, null));

        // Another tenant, holding a same-numbered student with a row on its own event.
        var other = TestData.NewSchool("ZZZ");
        db.Schools.Add(other);
        var otherEvent = TestData.NewEvent(other.Id, EventStatus.Open, attendanceMode, 15, EventStart);
        db.Events.Add(otherEvent);
        var otherStudent = TestData.NewStudent(other.Id, "2023-0001", "Maria", "Reyes", "Santos");
        db.Students.Add(otherStudent);
        db.AttendanceRecords.Add(Row(other.Id, otherEvent.Id, otherStudent.Id, null, MariaCheckIn,
            AttendanceStatus.Present, CaptureMethod.Manual, null));

        await db.SaveChangesAsync();
        return new World(school.Id, ev.Id, otherEvent.Id);
    }

    private static AttendanceRecord Row(
        Guid schoolId, Guid eventId, Guid? studentId, Guid? personnelId, DateTime? checkIn, string status,
        string method, Guid? cardId, DateTime? checkOut = null) => new()
    {
        SchoolId = schoolId,
        EventId = eventId,
        StudentId = studentId,
        PersonnelId = personnelId,
        RfidCardId = cardId,
        CheckInAt = checkIn,
        CheckOutAt = checkOut,
        Status = status,
        CaptureMethod = method,
    };

    private async Task<(EamsApiFactory Factory, HttpClient Client)> SignedInAsync(World world)
    {
        var factory = new EamsApiFactory(Sql.ConnectionString);
        return (factory, await SignedInClientAsync(factory, world.SchoolId));
    }

    /// <summary>The list's rows for the same query, as the CSV cells the grid would show (Single mode).</summary>
    private static async Task<List<List<string>>> ListAsCsvRowsAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync($"{ListRoute}?{query}&pageSize=200");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {ListRoute}?{query}: {(int)response.StatusCode} {body}");

        using var json = JsonDocument.Parse(body);
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(json.RootElement.GetProperty("total").GetInt32(), items.Count);

        return items.Select(i =>
        {
            var personnel = i.GetProperty("personType").GetString() == AttendeePersonType.Personnel;
            var checkIn = i.GetProperty("checkInAt");
            return new List<string>
            {
                personnel ? "Personnel" : "Student",
                (personnel ? i.GetProperty("personnelNumber") : i.GetProperty("studentNumber")).GetString() ?? "",
                (personnel ? i.GetProperty("personnelName") : i.GetProperty("studentName")).GetString() ?? "",
                checkIn.ValueKind == JsonValueKind.Null
                    ? ""
                    : checkIn.GetDateTime().ToUniversalTime().AddHours(8)
                        .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                i.GetProperty("status").GetString()!,
                i.GetProperty("captureMethod").GetString()!,
            }.Select(AsWritten).ToList();
        }).ToList();
    }

    /// <summary>What a spreadsheet-safe file holds for <paramref name="value"/>: a formula trigger gets a leading <c>'</c> (OWASP).</summary>
    private static string AsWritten(string value) =>
        value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" + value : value;

    private static string Q(string name, string value) => $"{name}={Uri.EscapeDataString(value)}";

    // ---------------------------------------------------------------------------- AC2: filter parity

    /// <summary>
    /// For each filter the grid offers (and their combination), the file's rows are the list's rows, in the
    /// list's order. The list is unpaged here (pageSize 200 over six rows) so its order is the whole order.
    /// The expected Check-in column re-derives Manila time from the list's UTC independently of the writer.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("personType=Student")]
    [InlineData("personType=Personnel")]
    [InlineData("personType=personnel")]
    [InlineData("studentNumber=2023-00")]
    [InlineData("studentNumber=EMP")]
    [InlineData("studentName=dela%20cruz")]
    [InlineData("studentName=Rizal")]
    [InlineData("cardUid=00-125")]
    [InlineData("cardUid=04a7")]
    [InlineData("personType=Student&studentName=Maria&cardUid=0012")]
    public async Task Export_rows_match_the_attendance_list_for_each_filter(string filter)
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var query = $"eventId={world.EventId}" + (filter.Length == 0 ? "" : "&" + filter);
        var expected = await ListAsCsvRowsAsync(client, query);
        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?{query}");

        Assert.Equal(LiveAttendanceCsv.HeaderFor(AttendanceMode.Single), csv.Header);
        Assert.Equal(expected, csv.Rows);
        Assert.DoesNotContain(csv.Rows, r => r[1] == "2023-0009");
    }

    /// <summary>AC3, verbatim: Personnel selected, export, and the file holds personnel data only — all of it.</summary>
    [Fact]
    public async Task Export_filtered_to_Personnel_contains_only_personnel_rows()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}&personType=Personnel");

        Assert.Equal(2, csv.Rows.Count);
        Assert.All(csv.Rows, r => Assert.Equal("Personnel", r[0]));
        Assert.Equal(["EMP-0001", "EMP-0002"], csv.Rows.Select(r => r[1]).Order().ToArray());
    }

    // ------------------------------------------------------------------------------- columns & format

    [Fact]
    public async Task Export_of_a_Single_event_has_no_Time_Out_column()
    {
        var world = await ArrangeAsync(AttendanceMode.Single);
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}");

        Assert.Equal(["Type", "ID No.", "Name", "Check-in (PHT)", "Status", "Method"], csv.Header);
        Assert.All(csv.Rows, r => Assert.Equal(6, r.Count));
    }

    [Fact]
    public async Task Export_of_a_TimeInOut_event_has_a_Time_Out_column_in_Manila_time()
    {
        var world = await ArrangeAsync(AttendanceMode.TimeInOut);
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}");

        Assert.Equal(
            ["Type", "ID No.", "Name", "Check-in (PHT)", "Time Out (PHT)", "Status", "Method"], csv.Header);
        var maria = Assert.Single(csv.Rows, r => r[1] == "2023-0001");
        Assert.Equal("2026-12-01 09:45:03", maria[4]);
        var juan = Assert.Single(csv.Rows, r => r[1] == "2023-0002");
        Assert.Equal("", juan[4]);
    }

    /// <summary>
    /// D2: Manila local, date and time to the second, truncated. 23:45:03.789 UTC on 30 Nov is 07:45:03 on
    /// 1 Dec in Manila; an absent row with no check-in is an empty cell, not "—".
    /// </summary>
    [Fact]
    public async Task Export_writes_check_in_in_Manila_time_to_the_second()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}");

        var maria = Assert.Single(csv.Rows, r => r[1] == "2023-0001");
        Assert.Equal(["Student", "2023-0001", "Maria Reyes Santos", "2026-12-01 07:45:03", "Present", "Rfid"], maria);
        var absent = Assert.Single(csv.Rows, r => r[1] == "2024-0200");
        Assert.Equal("", absent[3]);
        Assert.Equal("Absent", absent[4]);
    }

    [Fact]
    public async Task Export_neutralises_a_formula_in_a_name_cell()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}");

        var row = Assert.Single(csv.Rows, r => r[1] == "2024-0100");
        Assert.Equal("'" + FormulaFirstName + " Reyes", row[2]);
        Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\") Reyes\"", csv.Text);
    }

    [Fact]
    public async Task Export_is_an_uncached_utf8_attachment_named_for_the_event_in_Manila()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var csv = await ExportCsv.GetAsync(client, $"{ExportRoute}?eventId={world.EventId}");

        Assert.Equal("text/csv; charset=utf-8", csv.Response.Content.Headers.ContentType!.ToString());
        Assert.True(csv.Response.Headers.CacheControl!.NoStore);
        Assert.Equal(
            $"EAMS-live-attendance-2026-12-01-{world.EventId:N}.csv",
            csv.Response.Content.Headers.ContentDisposition!.FileName?.Trim('"'));
        Assert.EndsWith("\r\n", csv.Text);
    }

    // ------------------------------------------------------------------------------------ refusals

    /// <summary>
    /// Every refusal the list makes, the export makes with the same status and the same <c>code</c> — the
    /// same validation, not a look-alike. The over-long fragments are the attributes' validation body,
    /// which carries no <c>code</c> on either route.
    /// </summary>
    [Theory]
    [InlineData("cardUid=-", "FragmentUnusable")]
    [InlineData("cardUid=%3A%3A", "FragmentUnusable")]
    [InlineData("personType=Staff", "UnknownPersonType")]
    [InlineData("studentNumber=TOO_LONG_NUMBER", null)]
    [InlineData("studentName=TOO_LONG_NAME", null)]
    [InlineData("cardUid=TOO_LONG_CARD", null)]
    public async Task Export_refuses_what_the_list_refuses_with_the_same_400(string filter, string? code)
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        filter = filter
            .Replace("TOO_LONG_NUMBER", new string('9', AttendanceListSearch.StudentNumberMaxLength + 1))
            .Replace("TOO_LONG_NAME", new string('a', AttendanceListSearch.StudentNameMaxLength + 1))
            .Replace("TOO_LONG_CARD", new string('A', AttendanceListSearch.CardUidMaxLength + 1));
        var query = $"eventId={world.EventId}&{filter}";

        var list = await client.GetAsync($"{ListRoute}?{query}");
        var export = await client.GetAsync($"{ExportRoute}?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, export.StatusCode);
        Assert.Equal(await CodeOfAsync(list), await CodeOfAsync(export));
        Assert.Equal(code, await CodeOfAsync(export));
    }

    [Fact]
    public async Task Export_without_eventId_is_a_400_EventIdRequired()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var response = await client.GetAsync($"{ExportRoute}?personType=Personnel");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("EventIdRequired", await CodeOfAsync(response));
    }

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    // -------------------------------------------------------------------------------- auth & tenancy

    [Fact]
    public async Task Export_without_a_credential_is_401()
    {
        var world = await ArrangeAsync();
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"{ExportRoute}?eventId={world.EventId}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Export_by_an_operator_without_attendance_read_is_403()
    {
        var world = await ArrangeAsync();
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await NoPermissionClientAsync(factory, world.SchoolId);

        var response = await client.GetAsync($"{ExportRoute}?eventId={world.EventId}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Export_of_another_schools_event_is_404_not_an_empty_file()
    {
        var world = await ArrangeAsync();
        var (factory, client) = await SignedInAsync(world);
        using var _ = factory;
        using var __ = client;

        var foreign = await client.GetAsync($"{ExportRoute}?eventId={world.OtherSchoolEventId}");
        var unknown = await client.GetAsync($"{ExportRoute}?eventId={Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>A signed-in operator holding no role at all, as <c>EventScanLogAuthorizationTests</c> builds one.</summary>
    internal async Task<HttpClient> NoPermissionClientAsync(EamsApiFactory factory, Guid schoolId)
    {
        const string password = "correct-horse-battery";
        var email = $"no-perms-{Guid.NewGuid():N}@usa.edu.ph";
        var userId = await CreateUserAsync(schoolId, email, password, EamsRoleNames.Viewer);

        await using (var db = NewDbContext())
        {
            await db.UserRoles.IgnoreQueryFilters().Where(ur => ur.UserId == userId).ExecuteDeleteAsync();
        }

        using var session = new AuthApiClient(factory);
        var login = await session.LoginAsync(email, password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return factory.CreateClient().WithBearer(session.AccessToken!);
    }
}
