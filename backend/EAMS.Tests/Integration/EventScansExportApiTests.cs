using System.Net;
using System.Net.Http.Json;
using EAMS.Application.Abstractions;
using EAMS.Application.Dtos;
using EAMS.Domain;
using EAMS.Tests.Integration.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EAMS.Tests.Integration;

/// <summary>
/// <c>GET /events/{id}/scans/export.csv</c> — the "Unrecognised scans" table as its own file
/// (EventsModuleEnhancement Task 1). Scans are written through the real tap path, so the rows exported are
/// the audit rows production writes; the expectation is <c>GET /events/{id}/scans</c> read over HTTP.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class EventScansExportApiTests : IntegrationTest
{
    public EventScansExportApiTests(SqlServerFixture sql) : base(sql) { }

    /// <summary>Ten decimal digits whose two leading zeros are part of the serial (MDVault #613).</summary>
    private const string LeadingZeroCard = "0012503326";
    private const string OtherCard = "DEADBEEF01";

    private static readonly DateTime EventStart = new(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc);

    private sealed record World(Guid SchoolId, Guid EventId, Guid OtherSchoolEventId);

    private async Task<World> ArrangeAsync(bool withScans = true)
    {
        Guid schoolId, eventId, otherEventId;
        await using (var db = NewDbContext())
        {
            var school = TestData.NewSchool("USA");
            db.Schools.Add(school);
            var ev = TestData.NewEvent(school.Id, EventStatus.Open, AttendanceMode.Single, 15, EventStart);
            db.Events.Add(ev);

            var other = TestData.NewSchool("ZZZ");
            db.Schools.Add(other);
            var otherEvent = TestData.NewEvent(other.Id, EventStatus.Open, AttendanceMode.Single, 15, EventStart);
            db.Events.Add(otherEvent);

            await db.SaveChangesAsync();
            (schoolId, eventId, otherEventId) = (school.Id, ev.Id, otherEvent.Id);
        }

        if (withScans)
        {
            // 23:45:03 UTC on 30 Nov = 07:45:03 on 1 Dec in Manila.
            await TapAsync(new TapRequest(eventId, LeadingZeroCard, null, "tap-1",
                new DateTime(2026, 11, 30, 23, 45, 3, DateTimeKind.Utc), LocalOutcome: "Found"));
            await TapAsync(new TapRequest(eventId, OtherCard, null, "tap-2", EventStart.AddMinutes(30)));
            await TapAsync(new TapRequest(otherEventId, OtherCard, null, "tap-foreign", EventStart.AddMinutes(31)));
        }

        return new World(schoolId, eventId, otherEventId);
    }

    private async Task TapAsync(TapRequest request)
    {
        await using var db = NewDbContext();
        var response = await AttendanceOn(db).TapAsync(request);
        Assert.Equal(TapOutcome.CardNotFound, response.Outcome);
    }

    private static string Route(Guid eventId) => $"/api/v1/events/{eventId}/scans/export.csv";

    [Fact]
    public async Task Scans_export_holds_the_scan_log_rows_in_its_order_under_the_panel_columns()
    {
        var world = await ArrangeAsync();
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await SignedInClientAsync(factory, world.SchoolId);

        var log = await client.GetFromJsonAsync<EventScanLogDto>($"/api/v1/events/{world.EventId}/scans");
        var csv = await ExportCsv.GetAsync(client, Route(world.EventId));

        Assert.NotNull(log);
        Assert.Equal(
            ["Card", "Scanned (PHT)", "Recorded (PHT)", "Outcome", "Reason", "Device said"], csv.Header);
        Assert.Equal(log.Scans.Count, csv.Rows.Count);
        Assert.Equal(2, csv.Rows.Count);
        Assert.Equal(log.Scans.Select(s => s.CardUid), csv.Rows.Select(r => r[0]));
        Assert.Equal(log.Scans.Select(s => s.ServerOutcome), csv.Rows.Select(r => r[3]));

        var zeros = Assert.Single(csv.Rows, r => r[0] == LeadingZeroCard);
        Assert.Equal("2026-12-01 07:45:03", zeros[1]);
        Assert.Equal("CardNotFound", zeros[3]);
        Assert.Equal("", zeros[4]);
        Assert.Equal("Found", zeros[5]);
        Assert.Contains($"\"{LeadingZeroCard}\"", csv.Text);
    }

    [Fact]
    public async Task Scans_export_is_an_uncached_attachment_named_for_the_event_in_Manila()
    {
        var world = await ArrangeAsync();
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await SignedInClientAsync(factory, world.SchoolId);

        var csv = await ExportCsv.GetAsync(client, Route(world.EventId));

        Assert.Equal("text/csv; charset=utf-8", csv.Response.Content.Headers.ContentType!.ToString());
        Assert.True(csv.Response.Headers.CacheControl!.NoStore);
        Assert.Equal(
            $"EAMS-unrecognised-scans-2026-12-01-{world.EventId:N}.csv",
            csv.Response.Content.Headers.ContentDisposition!.FileName?.Trim('"'));
    }

    [Fact]
    public async Task Scans_export_of_an_event_with_no_scans_is_the_header_alone()
    {
        var world = await ArrangeAsync(withScans: false);
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await SignedInClientAsync(factory, world.SchoolId);

        var csv = await ExportCsv.GetAsync(client, Route(world.EventId));

        Assert.Single(csv.Records);
    }

    [Fact]
    public async Task Scans_export_without_a_credential_is_401()
    {
        var world = await ArrangeAsync(withScans: false);
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Route(world.EventId))).StatusCode);
    }

    [Fact]
    public async Task Scans_export_by_an_operator_without_events_read_is_403()
    {
        var world = await ArrangeAsync(withScans: false);
        using var factory = new EamsApiFactory(Sql.ConnectionString);

        const string password = "correct-horse-battery";
        var email = $"no-perms-{Guid.NewGuid():N}@usa.edu.ph";
        var userId = await CreateUserAsync(world.SchoolId, email, password, EamsRoleNames.Viewer);
        await using (var db = NewDbContext())
        {
            await db.UserRoles.IgnoreQueryFilters().Where(ur => ur.UserId == userId).ExecuteDeleteAsync();
        }

        using var session = new AuthApiClient(factory);
        Assert.Equal(HttpStatusCode.OK, (await session.LoginAsync(email, password)).StatusCode);
        using var client = factory.CreateClient().WithBearer(session.AccessToken!);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route(world.EventId))).StatusCode);
    }

    [Fact]
    public async Task Scans_export_of_another_schools_event_is_404()
    {
        var world = await ArrangeAsync();
        using var factory = new EamsApiFactory(Sql.ConnectionString);
        using var client = await SignedInClientAsync(factory, world.SchoolId);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Route(world.OtherSchoolEventId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Route(Guid.NewGuid()))).StatusCode);
    }
}
