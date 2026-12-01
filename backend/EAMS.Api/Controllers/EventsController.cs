using System.ComponentModel.DataAnnotations;
using EAMS.Api.Authentication;
using EAMS.Api.Authorization;
using EAMS.Api.Reports;
using EAMS.Application.Abstractions;
using EAMS.Application.Dtos;
using EAMS.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace EAMS.Api.Controllers;

// Permission codes per Technical Plan §6.3. The [Authorize] on each action enforces the code; the
// [HasPermissionNotEnforced] beside it records the same code for the registry tests.
[ApiController]
[Route("api/v1/events")]
public class EventsController : ControllerBase
{
    /// <summary>
    /// The machine-readable half of §6's RFC 7807 body, as on <c>StudentsController</c> and
    /// <c>AcademicController</c>.
    ///
    /// <para>
    /// <b>Stamped on the audience-resolve refusals only, and the asymmetry is deliberate rather than an
    /// oversight.</b> The §6.3 write surface above predates this convention and its problem bodies carry
    /// <c>title</c> and <c>detail</c> alone; adding <c>code</c> to them is additive and probably right,
    /// but it changes bodies clients are already reading and is not this change's to make. D-50's two
    /// refusal tokens are published contract from the day they ship — <c>UnknownAudienceField</c> is the
    /// signal a filter builder branches on — so they arrive with the field a client is meant to read.
    /// </para>
    /// </summary>
    internal const string ErrorCodeProperty = "code";

    private readonly IEventService _events;
    public EventsController(IEventService events) => _events = events;

    // ---------------------------------------------------------------------------------- reads

    /// <summary><c>GET /events</c> — the event list, optionally filtered by status.</summary>
    /// <remarks>
    /// <para>
    /// <b>Two credentials reach this route.</b> A signed-in operator with <c>events.read</c> lists any
    /// status. A capture device lists with its device key, which is what the capture app's event picker
    /// has always done — and a device is answered with its school's <c>Open</c> events <b>only</b>,
    /// whatever <c>status</c> it sends, because those are the only events it can tap for and a stolen
    /// kiosk key has no business enumerating drafts or history. See <c>DeviceKeyOrBearer</c>.
    /// </para>
    /// </remarks>
    /// <param name="status">
    /// <c>Draft</c>, <c>Open</c>, <c>Closed</c> or <c>Cancelled</c>. A capture client wants
    /// <c>?status=Open</c> — a tap against any other status is <c>400 EventNotOpen</c>. Ignored for a
    /// device key, which always receives <c>Open</c>.
    /// </param>
    /// <param name="page">
    /// 1-based page number, default 1. Out-of-range values are clamped, never refused; the response
    /// echoes the page actually served.
    /// </param>
    /// <param name="pageSize">
    /// Rows per page. Default 50, maximum 200 — a larger value is clamped to the maximum and the
    /// response says so in its own <c>pageSize</c>.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">One page of matching events, possibly empty.</response>
    /// <response code="401">No credential, or an invalid one.</response>
    /// <response code="403">A token without <c>events.read</c>, or a revoked key or inactive device.</response>
    [HttpGet]
    [Authorize(AuthenticationSchemes = DeviceKeyOrBearer.AuthenticationScheme, Policy = DeviceKeyOrBearer.EventsListPolicy)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.AttendanceCapture)]
    [ProducesResponseType(typeof(PagedResult<EventDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PagedResult<EventDto>>> List(
        [FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize,
        [FromServices] IDeviceContext device, CancellationToken ct)
    {
        // A device sees what it can capture for, and nothing else.
        var effectiveStatus = device.DeviceId is null ? status : EventStatus.Open;
        return Ok(await _events.ListAsync(effectiveStatus, PageRequest.From(page, pageSize), ct));
    }

    /// <summary><c>GET /events/{id}</c> — one event.</summary>
    /// <remarks>
    /// The event's own record only. Its counts are <c>GET /events/{id}/summary</c> and its audience is
    /// <c>GET /events/{id}/roster</c> — kept apart so rendering an event detail page does not pay for
    /// aggregates the caller may not be showing.
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The event.</response>
    /// <response code="404">No such event, or it is soft-deleted.</response>
    [HttpGet("{id:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(EventDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventDto>> Get(Guid id, CancellationToken ct)
    {
        var e = await _events.GetAsync(id, ct);
        return e is null ? NotFound() : Ok(e);
    }

    /// <summary>
    /// <c>GET /events/{id}/summary</c> — the §6.7/§12 Event Attendance Summary.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><c>expected</c> is the invited population, not the number who tapped</b> (ADR-003 D-19):
    /// students in the event's attached groups plus its individually attached students, de-duplicated.
    /// Zero means no audience is attached, and nothing falls back to a row count in that case — a
    /// denominator that silently changes definition depending on whether a table is empty is worse than
    /// one that is honestly absent.
    /// </para>
    ///
    /// <para>
    /// <b><c>attendanceRate</c> cannot exceed 100</b>, structurally rather than by clamping: numerator
    /// and denominator are both computed over the expected set. Walk-ins are therefore not in it — they
    /// are counted as <c>unexpected</c>, and <c>GET /events/{id}/roster</c> names them.
    /// </para>
    ///
    /// <para>
    /// <b>This read is unbounded, and that is the difference from the identical object inside
    /// <c>GET /attendance/live/{eventId}</c>.</b> There is no cursor here and therefore no ceiling: it
    /// counts every committed row at the moment it runs. The live endpoint bounds the same counters by
    /// its own cursor ceiling so the headline number cannot exceed the list of names under it; the two
    /// converge as soon as any in-flight write commits.
    /// </para>
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The summary.</response>
    /// <response code="404">No such event, or it is soft-deleted.</response>
    //
    // JUDGEMENT CALL, flagged rather than buried: §6.7 assigns `reports.read` to the equivalent
    // report (`GET /reports/event/{eventId}/summary`), but this endpoint lives on the events resource
    // and returns an event's own counts, so `events.read` is what a caller who can already open the
    // event would expect to need. Decided this way because the alternative gates a number the event
    // detail page renders inline behind a second, unrelated permission — a UI that shows the event
    // and an empty summary box. If §12's reporting module later moves this under /reports, it should
    // move to `reports.read` with it; that is one attribute, and Phase 6 will be looking at all of
    // them anyway.
    [HttpGet("{id:guid}/summary")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(EventSummaryDto), StatusCodes.Status200OK)]
    // typeof: [ApiController] turns NotFound() into a ProblemDetails, so declaring the status alone
    // publishes a 404 the document says carries no body — while 4e's <response> paragraph above
    // describes one.
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventSummaryDto>> Summary(Guid id, CancellationToken ct)
    {
        var summary = await _events.GetSummaryAsync(id, ct);
        return summary is null ? NotFound() : Ok(summary);
    }

    /// <summary>
    /// §6.3 <c>GET /events/{id}/roster</c> — expected versus actual, and the source of §12's Absentee
    /// Report. <c>events.read</c> for the same reason the summary carries it.
    /// </summary>
    [HttpGet("{id:guid}/roster")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(EventRosterDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventRosterDto>> Roster(Guid id, CancellationToken ct)
    {
        var roster = await _events.GetRosterAsync(id, ct);
        return roster is null ? NotFound() : Ok(roster);
    }

    /// <summary>
    /// <c>GET /events/{id}/untapped</c> — the expected audience, students and personnel, who have no
    /// attendance row on this event yet: the manual-attendance picker's candidates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why not <c>/roster</c>.</b> The roster is the whole expected-versus-actual report with its
    /// counts, unpaged and on <c>events.read</c>; this is the picker's input, paged and searched in SQL so a
    /// 20,000-person audience costs one page, and on <c>attendance.write</c> because only someone who can
    /// mark attendance needs it.
    /// </para>
    ///
    /// <para>
    /// The expected set is the one the summary counts. A <c>Closed</c> event answers from its frozen
    /// audience, which the close has already given an <c>Absent</c> row each, so it is normally empty.
    /// </para>
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="search">Fragment over first name, last name and number. Blank for none.</param>
    /// <param name="personType"><c>Student</c> or <c>Personnel</c> (any casing); leave out for both.</param>
    /// <param name="page">1-based page number, default 1. Out-of-range values are clamped.</param>
    /// <param name="pageSize">Rows per page. Default 50, maximum 200.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">One page, ordered by last name, first name, then number.</response>
    /// <response code="400"><c>personType</c> was neither value (<c>code: UnknownPersonType</c>), or
    /// <c>search</c> was too long.</response>
    /// <response code="401">No token, or an expired one.</response>
    /// <response code="403">Signed in, but without <c>attendance.write</c>.</response>
    /// <response code="404">No such event in this tenant.</response>
    [HttpGet("{id:guid}/untapped")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.AttendanceWrite)]
    [HasPermissionNotEnforced(EamsPermissions.AttendanceWrite)]
    [ProducesResponseType(typeof(PagedResult<UntappedPersonDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PagedResult<UntappedPersonDto>>> Untapped(
        Guid id,
        [FromQuery][StringLength(EventUntapped.SearchMaxLength)] string? search,
        [FromQuery] string? personType,
        [FromQuery] int? page, [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        // Refused, not ignored, as on GET /attendance: a typo read as "both" would put students in a
        // Personnel-only picker.
        string? canonicalPersonType = null;
        if (!string.IsNullOrWhiteSpace(personType))
        {
            if (!AttendeePersonType.TryNormalize(personType, out var canonical))
            {
                var problem = ProblemDetailsFactory.CreateProblemDetails(
                    HttpContext, statusCode: StatusCodes.Status400BadRequest,
                    title: "That untapped search cannot be run.",
                    detail: $"personType must be '{AttendeePersonType.Student}' or " +
                            $"'{AttendeePersonType.Personnel}'. Leave it out to list both.");
                problem.Extensions[ErrorCodeProperty] = AttendanceController.UnknownPersonTypeCode;
                return StatusCode(StatusCodes.Status400BadRequest, problem);
            }

            canonicalPersonType = canonical;
        }

        var result = await _events.GetUntappedAsync(
            id, search, canonicalPersonType, PageRequest.From(page, pageSize), ct);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// <c>GET /events/{id}/scans</c> - scans at this event that resolved to no student.
    ///
    /// <para>
    /// <b>The complement of the roster, and the only place this population appears.</b> A scan whose
    /// card resolves becomes an attendance row and is reported by <c>/roster</c> and the attendance
    /// list. One that resolves to nobody is a <c>CardNotFound</c> rejection - an HTTP response and
    /// nothing more - so before this report existed, "nobody scanned" and "somebody scanned a card we
    /// could not place" were the same absence of evidence. The second is the one worth investigating,
    /// and it was the one being discarded.
    /// </para>
    ///
    /// <para>
    /// <c>events.read</c> rather than <c>attendance.read</c>: it is read from the event page, beside
    /// the roster it completes, and a permission split that puts half of one screen behind a second
    /// grant is a permission split nobody configures correctly.
    /// </para>
    /// </summary>
    /// <response code="200">The scans, most recent first, with total and distinct-card counts.</response>
    /// <response code="404">No such event in this tenant.</response>
    /// <remarks>
    /// <para>
    /// <b>Bearer only</b>, like every other action on this controller. A device key is scoped to
    /// <c>attendance.capture</c> and has no business reading a report; binding the policy to a scheme
    /// rather than to a claim alone is what stops a capture credential satisfying an operator's
    /// permission.
    /// </para>
    ///
    /// <para>
    /// <b>Tenancy now comes from the token, not the development pin</b> - see ADR-001 D-6 and
    /// <c>AuthTenancyReachTests</c>. It is safe here because the event's existence is checked through
    /// the ordinary filtered set before any audit row is read, so the scan rows are reached only via
    /// an event id the caller's tenant already resolved.
    /// </para>
    /// </remarks>
    /// <response code="401">No token, or an expired one.</response>
    /// <response code="403">Signed in, but without <c>events.read</c>.</response>
    [HttpGet("{id:guid}/scans")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(EventScanLogDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventScanLogDto>> Scans(Guid id, CancellationToken ct)
    {
        var log = await _events.GetScanLogAsync(id, ct);
        return log is null ? NotFound() : Ok(log);
    }

    /// <summary>
    /// <c>GET /events/{id}/scans/export.csv</c> - the "Unrecognised scans" table as a CSV.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The same scans as <c>GET /events/{id}/scans</c></b>, from the same read, in its order (most
    /// recent first), every one of them - the separate export the event page offers beside the attendance
    /// one, under the same <c>events.read</c>. Bearer only.
    /// </para>
    ///
    /// <para>
    /// Columns: <c>Card, Scanned (PHT), Recorded (PHT), Outcome, Reason, Device said</c>. Times are
    /// Philippine time (UTC+08:00), date and time to the second. Card serials are written as stored, leading
    /// zeros included, in a quoted text cell. UTF-8 with a BOM, every cell quoted and formula-neutralised,
    /// <c>Cache-Control: no-store</c>, named <c>EAMS-unrecognised-scans-{startDate}-{eventId}.csv</c>
    /// (start date in Manila).
    /// </para>
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The CSV file, as an attachment. A header row alone when there were no such scans.</response>
    /// <response code="401">No token, or an expired one.</response>
    /// <response code="403">Signed in, but without <c>events.read</c>.</response>
    /// <response code="404">No such event in this tenant.</response>
    [HttpGet("{id:guid}/scans/export.csv")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, UnrecognisedScansCsv.ContentType)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ScansExportCsv(Guid id, CancellationToken ct)
    {
        // The event first, for the file name; both reads check tenancy through the filtered set.
        var ev = await _events.GetAsync(id, ct);
        if (ev is null) return NotFound();

        var log = await _events.GetScanLogAsync(id, ct);
        if (log is null) return NotFound();

        // It lists card serials and, on a refused personnel tap, who they belong to; no copy kept anywhere.
        Response.Headers.CacheControl = "no-store";
        return File(UnrecognisedScansCsv.Write(log), UnrecognisedScansCsv.ContentType,
            UnrecognisedScansCsv.FileNameFor(ev));
    }

    /// <summary>
    /// <c>GET /events/personnel-picker</c> — the school's personnel, narrowed to what choosing someone for
    /// an event or a pre-registration needs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists (ADR-015 D-104).</b> <c>GET /personnel</c> moved to <c>personnel.read</c>, which an
    /// Organizer does not hold, and the staff pickers still have to work for them. So the Organizer gets
    /// this instead of that grant: each item is exactly <c>id</c>, <c>personnelNumber</c> and
    /// <c>fullName</c>, and a card UID, an email or a department stays behind <c>personnel.read</c>.
    /// </para>
    ///
    /// <para>
    /// The same rows, in the same order, as <c>GET /personnel</c> with no filter: not-deleted, this school,
    /// <c>Inactive</c> included. A literal segment, so the <c>guid</c> constraint keeps it off
    /// <c>GET /events/{id}</c>.
    /// </para>
    /// </remarks>
    /// <param name="page">1-based page number, default 1. Out-of-range values are clamped.</param>
    /// <param name="pageSize">Rows per page. Default 50, maximum 200.</param>
    /// <param name="personnel">The personnel read, which owns the order this shares with <c>GET /personnel</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">One page, possibly empty.</response>
    /// <response code="401">No token, or an expired one.</response>
    /// <response code="403">Signed in, but without <c>events.write</c>.</response>
    [HttpGet("personnel-picker")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(PagedResult<PersonnelPickerItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PagedResult<PersonnelPickerItemDto>>> PersonnelPicker(
        [FromQuery] int? page, [FromQuery] int? pageSize,
        [FromServices] IPersonnelService personnel, CancellationToken ct)
        => Ok(await personnel.PickerAsync(PageRequest.From(page, pageSize), ct));

    // --------------------------------------------------------------------------------- writes

    /// <summary>
    /// §6.3 <c>POST /events</c>. Always creates a <c>Draft</c>; <c>PATCH /events/{id}/status</c> is the
    /// only way to move it, which is what makes the roster freeze unskippable.
    /// </summary>
    [HttpPost]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventDto>> Create(
        [FromBody] EventWriteRequest request, CancellationToken ct)
    {
        var response = await _events.CreateAsync(request, ct);
        if (response.Outcome != EventWriteOutcome.Saved) return Failure(response);

        return CreatedAtAction(nameof(Get), new { id = response.Event!.Id }, response.Event);
    }

    /// <summary><c>PUT /events/{id}</c> — update an event.</summary>
    /// <remarks>
    /// A full replace of the event's own fields; the audience is not part of this body and moves through
    /// the <c>attendees</c> routes instead. A status transition the event cannot make is <c>409</c>
    /// rather than <c>400</c> — the request is well-formed, the event is simply not in a state that
    /// allows it.
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="request">The new field values.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The updated event.</response>
    /// <response code="400">The body is invalid.</response>
    /// <response code="404">No such event, or it is soft-deleted.</response>
    /// <response code="409">The event's current status does not allow this change.</response>
    [HttpPut("{id:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventDto>> Update(
        Guid id, [FromBody] EventWriteRequest request, CancellationToken ct)
    {
        var response = await _events.UpdateAsync(id, request, ct);
        return response.Outcome == EventWriteOutcome.Saved ? Ok(response.Event) : Failure(response);
    }

    /// <summary>
    /// §6.3 <c>PATCH /events/{id}/status</c> — Open / Close / Cancel.
    ///
    /// <para>
    /// Closing materializes the expected roster as <c>Absent</c> records; the response message says how
    /// many. An illegal transition is a 400 naming what <em>is</em> reachable, never a silent write.
    /// </para>
    /// </summary>
    [HttpPatch("{id:guid}/status")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventDto>> ChangeStatus(
        Guid id, [FromBody] EventStatusRequest request, CancellationToken ct)
    {
        var response = await _events.ChangeStatusAsync(id, request.Status, ct);
        return response.Outcome == EventWriteOutcome.Saved ? Ok(response.Event) : Failure(response);
    }

    /// <summary>§6.3 <c>DELETE /events/{id}</c> — soft (§4.5 <c>IsDeleted</c>).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var response = await _events.DeleteAsync(id, ct);
        return response.Outcome == EventWriteOutcome.Saved ? NoContent() : Failure(response);
    }

    // ------------------------------------------------------------------------------- audience

    /// <summary>
    /// <c>POST /events/audience/resolve</c> — how many students a filter matches, who they are, and a
    /// preview (D-50/D-51). <b>A read that writes nothing, despite the verb.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Read-only and idempotent.</b> It resolves an audience; it does not attach one, does not touch
    /// an event, and can be called on every keystroke of a filter builder. <c>POST</c> rather than
    /// <c>GET</c> because the filter set is a structured body — a list of rows, each with a list of
    /// values — which outgrows a query string as fields are added, and encoding it into one would make
    /// the encoding part of the contract.
    /// </para>
    ///
    /// <para>
    /// <b>Not under <c>/events/{id}</c>, because it is not about an event.</b> It is the query the
    /// create-event screen runs <em>before</em> there is an event to attach anything to, and pinning it
    /// to an id would force the UI to create a draft in order to count.
    /// </para>
    ///
    /// <para>
    /// <b>Five fields, and the list is closed on purpose.</b> <c>College</c>, <c>Program</c>,
    /// <c>YearLevel</c>, <c>Section</c>, <c>Course</c> — each resolving through <c>StudentTermRecords</c>
    /// or <c>Enrollments</c>. The student record's own <c>course</c>/<c>yearLevel</c>/<c>section</c>
    /// columns are unreachable from here by construction: they are the ADR-001 D-2 display cache, they
    /// are single-valued, and 12 of the 52 students in the real roster sit in more than one section — so
    /// a section filter reading them returns a plausible, non-empty, incomplete answer. See
    /// <see cref="EAMS.Domain.AudienceField"/>.
    /// </para>
    ///
    /// <para>
    /// <b>Values within a row union; rows intersect (D-51).</b> <c>Year is any of 2, 3</c> plus
    /// <c>Program is BSIT</c> is <c>(year 2 or 3) and BSIT</c>. A row with no values is ignored rather
    /// than treated as "match nobody" — it is a half-finished edit. An unregistered field is
    /// <c>400 UnknownAudienceField</c> and a value the field cannot hold is
    /// <c>400 InvalidAudienceFilterValue</c>; neither is ever silently dropped, because a filter that
    /// vanishes reports a count nobody asked for.
    /// </para>
    ///
    /// <para>
    /// <b>At most twenty rows per request</b> —
    /// <see cref="EAMS.Domain.AudienceResolutionLimits.MaxFilterRows"/>. More is
    /// <c>400 TooManyFilterRows</c>, refused before the term is resolved and before anything is read.
    /// There are only five filterable fields, so twenty is four times what naming each of them once
    /// costs; past that each extra row is another condition the database has to plan, and enough of them
    /// compose a query the server cannot plan at all. The excess rows are refused rather than dropped
    /// for the same reason as everything above: rows narrow each other, so ignoring one widens the
    /// audience.
    /// </para>
    ///
    /// <para>
    /// <b><c>count</c> describes exactly what the filter matches and is bounded by nothing.</b>
    /// <c>studentIds</c> is capped, and when the cap bites <c>studentIdsTruncated</c> says so — see
    /// <see cref="AudienceResolutionDto"/> for why this response publishes a number larger than the list
    /// under it rather than a list that quietly describes less than the number.
    /// </para>
    /// </remarks>
    /// <param name="request">The term (optional — the current one by default) and the filter rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The resolution. Matching nobody is a 200 with <c>count: 0</c>.</response>
    /// <response code="400">A filter row named an unknown field, or a value the field cannot hold, or the set carried more rows than the ceiling.</response>
    //
    // JUDGEMENT CALL, flagged rather than buried: `events.write`, not the `events.read` every other read
    // on this controller carries. Two reasons, and the second is the one that decided it. First, this
    // endpoint exists only to build an audience, and attaching one is a write — a caller who may not
    // attach has nothing to do with the answer. Second, unlike /roster and /attendees it is *not*
    // scoped to an event somebody already assembled: an empty filter set resolves the whole term, so
    // under `events.read` anyone who can list events could enumerate every student in the institution,
    // which is a side door onto `students.read`. The attribute enforces nothing (ADR-001 D-6), so this
    // is a declaration of intent on the list Phase 6 walks, and the narrower declaration is the
    // reversible mistake.
    [HttpPost("audience/resolve")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(AudienceResolutionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AudienceResolutionDto>> ResolveAudience(
        [FromBody] AudienceResolveRequest request, CancellationToken ct)
    {
        var response = await _events.ResolveAudienceAsync(request, ct);

        return response.Outcome == AudienceResolveOutcome.Ok
            ? Ok(response.Resolution)
            : ResolveFailure(response);
    }

    /// <summary>
    /// <c>GET /events/{id}/attendees</c> — what is currently attached to this event's audience.
    /// <c>events.read</c>, matching the sibling reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The read half of <c>POST /events/{id}/attendees</c> and the two <c>DELETE</c> sub-resources:
    /// every id returned here is one those routes accept. It reports the §4.8 rows — which groups and
    /// which individually-named students — not the population they resolve to. <c>expected</c> is the
    /// resolved size, and it is the same number <c>GET /events/{id}/summary</c> and
    /// <c>GET /events/{id}/roster</c> report.
    /// </para>
    ///
    /// <para>
    /// <b><c>isFrozen</c> is the discriminator and <c>students</c> means two different things on either
    /// side of it.</b> On a live event (<c>Draft</c>/<c>Open</c>) it lists the individually-attached
    /// students. On a terminal event (<c>Closed</c> or <c>Cancelled</c> — <c>isFrozen: true</c>) it is
    /// <b>empty by contract</b>: the freeze wrote the entire resolved audience down as individual rows,
    /// so returning them here would duplicate the roster in an unbounded response. Empty there does not
    /// mean nobody was attached. <b>The per-student frozen set is <c>GET /events/{id}/roster</c></b>;
    /// <c>expected</c> and <c>groups</c> carry the size and the cohort.
    /// </para>
    ///
    /// <para>
    /// <c>groups</c> is returned whatever the status. On a terminal event those rows are the historical
    /// record of which cohort was invited — nothing resolves them any more, and keeping them is the
    /// reason the freeze does not delete them.
    /// </para>
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="200">The attached audience.</response>
    /// <response code="404">No such event, or it is soft-deleted.</response>
    [HttpGet("{id:guid}/attendees")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsRead)]
    [HasPermissionNotEnforced(EamsPermissions.EventsRead)]
    [ProducesResponseType(typeof(EventAudienceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<EventAudienceDto>> Audience(Guid id, CancellationToken ct)
    {
        var audience = await _events.GetAudienceAsync(id, ct);
        return audience is null ? NotFound() : Ok(audience);
    }

    /// <summary>
    /// §6.3 <c>POST /events/{id}/attendees</c> — associate <c>{studentGroupIds[], studentIds[]}</c>.
    /// Idempotent; the response reports what was attached versus what already was.
    /// </summary>
    [HttpPost("{id:guid}/attendees")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventAudienceResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventAudienceResultDto>> AttachAudience(
        Guid id, [FromBody] EventAudienceRequest request, CancellationToken ct)
    {
        var response = await _events.AttachAudienceAsync(id, request, ct);
        return response.Outcome == EventWriteOutcome.Saved
            ? Ok(response.Result)
            : AudienceFailure(response);
    }

    /// <summary>
    /// Detaches one group. Sub-resource <c>DELETE</c>s rather than a body on <c>DELETE
    /// /attendees</c>: a request body on <c>DELETE</c> is legal but is dropped by enough proxies and
    /// client libraries to be a poor contract to publish, and the plan does not define removal at all.
    ///
    /// <para>
    /// 204 whether or not the group was attached — the postcondition holds either way, so a retry is
    /// safe. A missing <em>event</em> is still 404: that one is named by the URL.
    /// </para>
    /// </summary>
    [HttpDelete("{id:guid}/attendees/groups/{studentGroupId:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DetachGroup(
        Guid id, Guid studentGroupId, CancellationToken ct)
    {
        var response = await _events.DetachGroupAsync(id, studentGroupId, ct);
        return response.Outcome == EventWriteOutcome.Saved ? NoContent() : AudienceFailure(response);
    }

    /// <summary>
    /// <c>DELETE /events/{id}/attendees/students/{studentId}</c> — detach one individually-attached
    /// student from the event's audience.
    /// </summary>
    /// <remarks>
    /// Idempotent, on the same reasoning as <see cref="DetachGroup"/>: detaching a student who is not
    /// attached is <c>204</c>, not <c>404</c>, so a retry is safe. A missing <em>event</em> is still
    /// <c>404</c> — that one is named by the URL.
    ///
    /// <para>
    /// Spelled out rather than left as <c>&lt;inheritdoc&gt;</c>: Swashbuckle does not resolve that tag,
    /// so this operation shipped with an empty description while looking documented in the source.
    /// </para>
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="studentId">The student to detach.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Detached, or was not attached.</response>
    /// <response code="404">No such event.</response>
    /// <response code="409">The event's status does not allow an audience change.</response>
    [HttpDelete("{id:guid}/attendees/students/{studentId:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DetachStudent(Guid id, Guid studentId, CancellationToken ct)
    {
        var response = await _events.DetachStudentAsync(id, studentId, ct);
        return response.Outcome == EventWriteOutcome.Saved ? NoContent() : AudienceFailure(response);
    }

    /// <summary>
    /// <c>DELETE /events/{id}/attendees/definitions/{definitionId}</c> — detach one reusable audience
    /// definition from the event's audience (ADR-007 D-69).
    /// </summary>
    /// <remarks>
    /// The third attach sub-resource, symmetric with <see cref="DetachGroup"/> and
    /// <see cref="DetachStudent"/>. Idempotent: detaching a definition that is not attached is
    /// <c>204</c>, not <c>404</c>, so a retry is safe. A missing <em>event</em> is still <c>404</c> — that
    /// one is named by the URL — and a terminal event's audience is locked (<c>409</c>).
    /// </remarks>
    /// <param name="id">The event.</param>
    /// <param name="definitionId">The audience definition to detach.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <response code="204">Detached, or was not attached.</response>
    /// <response code="404">No such event.</response>
    /// <response code="409">The event's status does not allow an audience change.</response>
    [HttpDelete("{id:guid}/attendees/definitions/{definitionId:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DetachDefinition(Guid id, Guid definitionId, CancellationToken ct)
    {
        var response = await _events.DetachDefinitionAsync(id, definitionId, ct);
        return response.Outcome == EventWriteOutcome.Saved ? NoContent() : AudienceFailure(response);
    }

    // --------------------------------------------------------------------- pre-registration (ADR-008)

    /// <summary>
    /// <c>POST /events/{eventId}/pre-registration/sessions</c> — link an existing pre-registration session
    /// to this event (ADR-008 D-71). A linked session REPLACES the section + definition union as the
    /// expected audience; the attached sections/definitions are kept but not resolved while linked, so this
    /// is reversible. Returns the refreshed audience read.
    /// </summary>
    /// <response code="200">Linked. The body is the event's audience read, now pre-registration-driven.</response>
    /// <response code="400">The session is unknown, from another tenant, or already linked to another event.</response>
    /// <response code="404">No such event.</response>
    /// <response code="409">The event is terminal, so its audience is frozen.</response>
    [HttpPost("{eventId:guid}/pre-registration/sessions")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventAudienceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventAudienceDto>> LinkPreRegistrationSession(
        Guid eventId, [FromBody] LinkPreRegistrationSessionRequest request, CancellationToken ct)
    {
        var response = await _events.LinkPreRegistrationSessionAsync(
            eventId, request.PreRegistrationSessionId, ct);
        return PreRegResult(response);
    }

    /// <summary>
    /// <c>DELETE /events/{eventId}/pre-registration/sessions/{sessionId}</c> — unlink a session (ADR-008
    /// D-71). Idempotent: succeeds whether or not the session was linked to this event. Returns the
    /// refreshed audience read, which reverts to the section + definition union once the last session is
    /// unlinked.
    /// </summary>
    /// <response code="200">Unlinked (or was not linked). The body is the event's audience read.</response>
    /// <response code="404">No such event.</response>
    /// <response code="409">The event is terminal, so its audience is frozen.</response>
    [HttpDelete("{eventId:guid}/pre-registration/sessions/{sessionId:guid}")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventAudienceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventAudienceDto>> UnlinkPreRegistrationSession(
        Guid eventId, Guid sessionId, CancellationToken ct)
    {
        var response = await _events.UnlinkPreRegistrationSessionAsync(eventId, sessionId, ct);
        return PreRegResult(response);
    }

    /// <summary>
    /// <c>POST /events/{eventId}/pre-registration/sessions/from-event</c> — create a pre-registration
    /// session pre-filled from the event (its single attached audience definition, capacity seeded from the
    /// event's current expected size) and link it in one step (ADR-008 D-71). Returns the refreshed audience
    /// read.
    /// </summary>
    /// <response code="200">Created and linked. The body is the event's audience read.</response>
    /// <response code="400">The event does not have exactly one attached audience definition to open the session against.</response>
    /// <response code="404">No such event.</response>
    /// <response code="409">The event is terminal, so its audience is frozen.</response>
    [HttpPost("{eventId:guid}/pre-registration/sessions/from-event")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = EamsPermissions.EventsWrite)]
    [HasPermissionNotEnforced(EamsPermissions.EventsWrite)]
    [ProducesResponseType(typeof(EventAudienceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EventAudienceDto>> CreatePreRegistrationFromEvent(
        Guid eventId, [FromBody] CreatePreRegistrationFromEventRequest request, CancellationToken ct)
    {
        var response = await _events.CreatePreRegistrationSessionFromEventAsync(eventId, request.Name, ct);
        return PreRegResult(response);
    }

    private ActionResult<EventAudienceDto> PreRegResult(EventPreRegistrationLinkResponse response) =>
        response.Outcome == EventWriteOutcome.Saved
            ? Ok(response.Audience)
            : Problem(response.Outcome, response.Message);

    // --------------------------------------------------------------------------------- mapping

    /// <summary>
    /// The §6 status-code contract for the events write surface, as one total function over
    /// <see cref="EventWriteOutcome"/>.
    ///
    /// <para>
    /// <b>Every member is listed instead of a <c>_ =&gt; Ok(...)</c> fall-through</b>, for the reason
    /// <c>AttendanceController.StatusCodeFor</c> records at length: a discard arm made "an outcome
    /// nobody mapped" indistinguishable from "an outcome that means success", and shipped a rejection
    /// as a 200. The final arm has to exist — C# does not treat a fully enumerated enum switch as
    /// exhaustive — but it throws rather than guessing, and
    /// <c>EventsControllerMappingTests</c> turns that into a test failure instead of a 500.
    /// </para>
    ///
    /// <para>
    /// <b>Why <see cref="EventWriteOutcome.EventLocked"/> is 409 while
    /// <see cref="EventWriteOutcome.IllegalTransition"/> is 400.</b> The split is the one
    /// <c>SisImportController</c> already draws. A bad transition names a target that is not reachable
    /// from this event's status under any circumstances — the request is wrong, and retrying it
    /// unchanged will always be wrong. A locked event rejects a payload that is entirely well formed
    /// and would be accepted against the same event in another state; that is a conflict with the state
    /// of the resource, which is what 409 is for.
    /// </para>
    /// </summary>
    internal static int StatusCodeFor(EventWriteOutcome outcome) => outcome switch
    {
        EventWriteOutcome.Saved => StatusCodes.Status200OK,

        EventWriteOutcome.NotFound => StatusCodes.Status404NotFound,

        // All four are the caller's payload: a field outside §4.5's rules, a transition the §4.5 status
        // graph does not have, or an id that resolves to nothing in this event's school.
        EventWriteOutcome.ValidationFailed
            or EventWriteOutcome.IllegalTransition
            or EventWriteOutcome.UnknownReference
            or EventWriteOutcome.NotACohort => StatusCodes.Status400BadRequest,

        // The request is fine; the resource's state forbids it. See the method remarks.
        EventWriteOutcome.EventLocked
            or EventWriteOutcome.NoSchoolResolved => StatusCodes.Status409Conflict,

        _ => throw new ArgumentOutOfRangeException(
            nameof(outcome), outcome,
            $"No HTTP status is mapped for this {nameof(EventWriteOutcome)}. Every outcome must be " +
            "mapped explicitly — see EventsControllerMappingTests."),
    };

    /// <summary>
    /// §6's declared error shape (RFC 7807), built through <see cref="ProblemDetailsFactory"/> so the
    /// <c>traceId</c> is stamped once, in <c>TracedProblemDetailsFactory</c>, rather than by each
    /// action — the same seam <c>SisImportController.ImportProblem</c> uses and for the same reason.
    /// </summary>
    private ObjectResult Failure(EventWriteResponse response) => Problem(response.Outcome, response.Message);

    private ObjectResult AudienceFailure(EventAudienceResponse response) =>
        Problem(response.Outcome, response.Message);

    private ObjectResult Problem(EventWriteOutcome outcome, string message)
    {
        var status = StatusCodeFor(outcome);
        return StatusCode(status, ProblemDetailsFactory.CreateProblemDetails(
            HttpContext, statusCode: status, title: TitleFor(outcome), detail: message));
    }

    /// <summary>
    /// The status contract for the D-50 audience resolver, as one total function over
    /// <see cref="AudienceResolveOutcome"/>.
    ///
    /// <para>
    /// <b>Every refusal is 400 and none is 409.</b> Unlike the write surface above there is no
    /// resource whose state could forbid anything — resolving reads and nothing more — so every failure
    /// here is a malformed request that will be malformed again on retry. That includes
    /// <see cref="AudienceResolveOutcome.TooManyFilterRows"/>: the ceiling is a fixed property of the
    /// endpoint rather than of load, so it is the request that is too big and not the server that is
    /// too busy — 400, never 429 or 503. <b>Nothing but
    /// <see cref="AudienceResolveOutcome.Ok"/> may answer 2xx</b>, for the reason
    /// <see cref="StatusCodeFor(EventWriteOutcome)"/> records: a caller that reads a success stops
    /// asking, and a filter that was refused reported as one is a count nobody re-checks.
    /// </para>
    ///
    /// <para>
    /// Fully enumerated with a throwing final arm rather than a <c>_ =&gt; Ok(...)</c> fall-through, for
    /// the reason every sibling mapping in this API records — a discard arm makes "an outcome nobody
    /// mapped" indistinguishable from "an outcome that means success".
    /// </para>
    /// </summary>
    internal static int StatusCodeFor(AudienceResolveOutcome outcome) => outcome switch
    {
        AudienceResolveOutcome.Ok => StatusCodes.Status200OK,

        AudienceResolveOutcome.UnknownAudienceField
            or AudienceResolveOutcome.InvalidAudienceFilterValue
            or AudienceResolveOutcome.TooManyFilterRows => StatusCodes.Status400BadRequest,

        _ => throw new ArgumentOutOfRangeException(
            nameof(outcome), outcome,
            $"No HTTP status is mapped for this {nameof(AudienceResolveOutcome)}. Every outcome must " +
            "be mapped explicitly, or an unmapped one ships as a success."),
    };

    /// <summary>
    /// The resolver's refusal body. Same <see cref="ProblemDetailsFactory"/> seam as
    /// <see cref="Problem(EventWriteOutcome, string)"/>, plus the <see cref="ErrorCodeProperty"/> token a
    /// filter builder branches on — see that constant for why only this route carries it.
    /// </summary>
    private ObjectResult ResolveFailure(AudienceResolveResponse response)
    {
        var status = StatusCodeFor(response.Outcome);
        var problem = ProblemDetailsFactory.CreateProblemDetails(
            HttpContext, statusCode: status, title: TitleFor(response.Outcome),
            detail: response.Message);

        // Derived from the outcome in one place so the token cannot drift from the status it arrives
        // with. `title` and `detail` are prose written for a person; this is the machine-readable half.
        problem.Extensions[ErrorCodeProperty] = response.Outcome.ToString();

        return StatusCode(status, problem);
    }

    private static string TitleFor(AudienceResolveOutcome outcome) => outcome switch
    {
        AudienceResolveOutcome.UnknownAudienceField => "That is not a filterable audience field.",
        AudienceResolveOutcome.InvalidAudienceFilterValue => "A filter value cannot be read.",
        AudienceResolveOutcome.TooManyFilterRows => "That filter set has too many rows.",
        _ => "The audience could not be resolved.",
    };

    private static string TitleFor(EventWriteOutcome outcome) => outcome switch
    {
        EventWriteOutcome.NotFound => "Event not found.",
        EventWriteOutcome.IllegalTransition => "That status change is not possible.",
        EventWriteOutcome.EventLocked => "The event's state forbids this change.",
        EventWriteOutcome.UnknownReference => "The audience names something that does not exist.",
        EventWriteOutcome.NotACohort => "That group is not a cohort.",
        EventWriteOutcome.NoSchoolResolved => "No school could be resolved.",
        _ => "The request could not be processed.",
    };
}
