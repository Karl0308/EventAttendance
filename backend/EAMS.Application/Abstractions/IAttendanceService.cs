using EAMS.Application.Dtos;

namespace EAMS.Application.Abstractions;

/// <summary>
/// Why the outcome is an enum and not an exception or a bare bool: the tap flow has several
/// non-exceptional failures that map to different HTTP statuses (404 vs 400). The service owns the
/// decision; the controller owns only the translation. Keeps HTTP concerns out of the service.
/// </summary>
public enum TapOutcome
{
    Recorded,
    DuplicateIgnored,
    CheckedOut,
    AlreadyRecorded,
    EventNotFound,
    EventNotOpen,
    CardNotFound,

    /// <summary>
    /// The request named a <c>DeviceId</c> that is not in <c>Devices</c>. A rejection rather than the
    /// foreign-key violation this used to be: §15 makes device registration a Phase 3 concern, so a
    /// wiped or re-provisioned handset holds a stale id, and §8.2's offline queue retries on 5xx.
    /// An unhandled FK violation therefore made every queued tap retry forever and the queue never
    /// drained. A 4xx tells the client to stop and re-register instead.
    ///
    /// <para>
    /// <b>It is also what a cross-tenant device gets</b>, since Phase 4b (D-27). A device whose
    /// <c>SchoolId</c> does not match the event's is "not registered" <em>to this event</em>, and
    /// saying so with the existing outcome rather than a new 403 is deliberate: a distinct status
    /// would confirm to the caller that the device exists somewhere else, which is a cross-tenant
    /// existence disclosure bought for no client benefit. The published contract already tells the
    /// mobile developer this token means "unknown device, or device belongs to another school".
    /// </para>
    /// </summary>
    DeviceNotRegistered,

    /// <summary>
    /// The body's <c>deviceId</c> disagrees with the authenticated device (Phase 4a design, D-26).
    ///
    /// <para>
    /// <b>A rejection rather than a silent override, and that is the whole decision.</b> The principal
    /// wins on the write either way — a body field cannot choose which device recorded a tap — so
    /// ignoring the mismatch would be *safe* and would still be wrong: the client believes it recorded
    /// a tap against device A, the row says device B, and its local queue and our table disagree about
    /// a key it will later retry on. Same reasoning the students surface applies to a derived field
    /// echoed back on a <c>PUT</c>: a value that is quietly discarded is worse than one that is
    /// refused, because only the refusal is discoverable.
    /// </para>
    /// </summary>
    DeviceMismatch,

    /// <summary>
    /// <c>tappedAt</c> is more than <see cref="EAMS.Domain.TapTimeWindow.FutureToleranceMinutes"/>
    /// minutes ahead of the server's clock (Phase 4c, D-36).
    ///
    /// <para>
    /// A device cannot observe a card that has not been presented yet, so this is always a drifted
    /// clock — and it is the drift direction that benefits the student, since a check-in dated forward
    /// past the grace boundary is exactly what a Late arrival would want. The response carries
    /// <c>serverTime</c>, so the client has what it needs to correct itself and resend.
    /// </para>
    ///
    /// <para>
    /// There is deliberately no matching outcome for the distant <em>past</em>: an old queued tap is
    /// the point of §8.2's offline sync. What bounds the past is
    /// <see cref="TappedAtOutsideEventWindow"/>, which bounds it by the event rather than by age.
    /// </para>
    /// </summary>
    TappedAtOutOfRange,

    /// <summary>
    /// <c>tappedAt</c> falls outside the event's window — <c>[StartAt − 60min, EndAt + 60min]</c> by
    /// default, per school via §4.13 (Phase 4c, D-36).
    ///
    /// <para>
    /// <b>Rejected rather than clamped, and that was the decision.</b> Clamping a skewed timestamp into
    /// the window would invent an observation nobody made, on the one field that decides Present vs
    /// Late — the same fabrication <c>AttendanceService.RecordsAnArrival</c> refuses when it declines to
    /// stamp a <c>CheckInAt</c> on an <c>Absent</c> row.
    /// </para>
    ///
    /// <para>
    /// It is checked on <em>submission-time-stamped</em> taps too (<c>tappedAt: null</c> means "now, on
    /// the server"). Exempting them would make omitting the field a way to bypass the window, which is
    /// the one bypass an attacker holding a guessed card UID would reach for first.
    /// </para>
    /// </summary>
    TappedAtOutsideEventWindow,

    /// <summary>
    /// A row of <c>POST /attendance/tap/batch</c> carried no <c>deviceTapId</c> (Phase 4d, D-33).
    /// Per-row, never batch-level: one unkeyed row does not spoil the other 199.
    ///
    /// <para>
    /// <b>Required on batch, optional on the single tap, and the asymmetry is the decision.</b> A tap
    /// arriving one at a time is being made <em>now</em> — if the response is lost the client can
    /// resend and, at worst, <c>AlreadyRecorded</c> absorbs it, because the
    /// <c>(EventId, StudentId, OccurrenceId)</c> index still holds. A tap arriving in a batch has by
    /// definition been sitting in a queue, and the queue's entire retry contract is
    /// "resend the batch, every row is idempotent". A row with no idempotency key cannot honour that:
    /// its only guard is the event/student index, which silently converts a retry into
    /// <c>AlreadyRecorded</c> and so loses the second genuine tap of a <c>TimeInOut</c> pair. Refusing
    /// it names the problem on the client's side where it can be fixed; accepting it would produce a
    /// row that looks recorded and is not replayable.
    /// </para>
    ///
    /// <para>
    /// Published as a 400 in the frozen token table, which is what makes it a "stop, bug on your side"
    /// rather than something the queue retries.
    /// </para>
    /// </summary>
    DeviceTapIdRequired,

    /// <summary>
    /// <c>POST /attendance/tap/batch</c> was sent more than <see cref="EAMS.Domain.TapBatchLimits.MaxRows"/>
    /// rows (Phase 4d, D-31). <b>The only outcome in this enum that is batch-level rather than
    /// per-row</b> — nothing was processed, so there are no row results to carry it.
    ///
    /// <para>
    /// The refusal echoes the limit in its problem body, so a client discovers the number it has to
    /// chunk to rather than being told a number it already sent was wrong. That is the one case in the
    /// frozen table whose guidance is "chunk, retry" instead of "stop retrying".
    /// </para>
    /// </summary>
    BatchTooLarge,

    /// <summary>
    /// The same card was counted less than the minimum tap interval ago — three seconds by default
    /// (client QA #470 B6; <see cref="EAMS.Domain.TapInterval"/>). Nothing was written to attendance.
    ///
    /// <para>
    /// <b>A success, HTTP 200, and <c>record</c> is the existing row unchanged.</b> A double tap is not
    /// an error the client can fix, and §8.2 step 4 treats a conflict as delivered: an older client that
    /// branches on the status line alone drops the row, which is exactly right.
    /// </para>
    ///
    /// <para>
    /// <b>Distinct from <see cref="AlreadyRecorded"/> on purpose.</b> B6.3 says the student sees nothing
    /// when a tap is ignored, and a device may reasonably show a message for <c>AlreadyRecorded</c>
    /// ("already checked in"). A separate token is what lets it stay silent for this one and only this
    /// one.
    /// </para>
    ///
    /// <para>
    /// <b>Never returned for a replay.</b> The <c>deviceTapId</c> replay check runs first, so a retry of a
    /// counted check-in or check-out is <see cref="DuplicateIgnored"/>. A suppressed tap stores no tap id,
    /// so its own retry is judged again and — while nothing has moved — comes back this token again.
    /// Each suppression is kept as an <c>attendance.scan.suppressed</c> audit row, never as attendance.
    /// </para>
    /// </summary>
    TooSoonIgnored,

    /// <summary>
    /// A personnel card whose holder is <c>Inactive</c> (ADR-015 D-95, QA Q4). Checked before audience
    /// membership. <b>404</b>, like <see cref="CardNotFound"/>: a poison row the device must show and drop,
    /// not a 403 ("stop and re-enrol") and not a 409 ("delivered") — see D-99.
    ///
    /// <para>
    /// Only a client that sent <c>X-EAMS-Capabilities: personnel</c> ever receives this token; without it
    /// the same tap is <see cref="CardNotFound"/>. The body carries <c>code</c>, <c>serverTime</c> and a
    /// generic <c>detail</c> — no name, no id. A scan-log row records it.
    /// </para>
    /// </summary>
    PersonnelInactive,

    /// <summary>
    /// A personnel card whose holder is not in this event's countable personnel set (ADR-015 D-95, QA Q3):
    /// <c>ExpectedPersonnelIds(event)</c>. <b>404</b>, for the reason <see cref="PersonnelInactive"/>
    /// records, and the same capable-clients-only, reveal-nothing body.
    ///
    /// <para>
    /// <b>The deliberate asymmetry with students:</b> a student walk-in is recorded and reported
    /// <c>unexpected</c>; a personnel walk-in is refused, because QA made the chosen audience the authority
    /// for personnel. The refusal is kept as scan-log evidence instead of attendance.
    /// </para>
    /// </summary>
    PersonnelNotInAudience,
}

public enum ManualOutcome
{
    Saved,
    EventNotFound,
    StudentNotFound,

    /// <summary>
    /// The status was outside §4.9's <see cref="EAMS.Domain.AttendanceStatus"/> set. Rejected rather
    /// than stored: a row whose status is in no bucket is counted by no summary, so the event totals
    /// stop reconciling — and an over-length one used to reach SQL Server and come back as a
    /// truncation 500.
    /// </summary>
    InvalidStatus,

    /// <summary>
    /// <c>notes</c> exceeded <see cref="EAMS.Domain.AttendanceNotes.MaxLength"/>. The other half of
    /// the same defect as <see cref="InvalidStatus"/>: both fields were written to a bounded
    /// <c>nvarchar</c> column unchecked, so an over-length value reached SQL Server and returned as
    /// error 2628 (truncation) — a 500 on input the caller got wrong, which is a 400.
    /// </summary>
    InvalidNotes,

    /// <summary>
    /// The request named neither a student nor a personnel member, or named both (ADR-015 D-99). 400:
    /// exactly one person is the subject of a manual entry, matching
    /// <c>CK_AttendanceRecords_StudentOrPersonnel</c>.
    /// </summary>
    PersonRequired,

    /// <summary>
    /// No personnel record with that id in the event's school, or, on a live event, only a soft-deleted
    /// one. A terminal event tests frozen membership instead (ADR-015 D-95). 404.
    /// </summary>
    PersonnelNotFound,

    /// <summary>
    /// The named member is <c>Inactive</c>, on an event that is still live (ADR-015 D-95). 404. Checked
    /// before audience membership, as on a tap. <b>Never on a terminal event</b>: there the test is
    /// membership of the frozen set alone, so a frozen member who has since gone inactive can still be
    /// marked by hand (ADR-003 D-17).
    /// </summary>
    PersonnelInactive,

    /// <summary>
    /// The named member is not in <c>ExpectedPersonnelIds(event)</c> (ADR-015 D-95). 404. On a terminal
    /// event that set is the frozen <c>EventPersonnel</c> rows, empty until B2's freeze writes them.
    /// </summary>
    PersonnelNotInAudience,
}

/// <summary>
/// The tap workflow's decision, plus the body a client sees.
///
/// <para>
/// <b>Build one through <see cref="For"/>, never through the constructor.</b> <c>TapResult.Code</c> is
/// a projection of <see cref="Outcome"/> and the two must never disagree — a response saying
/// <c>CheckedOut</c> in one field and <c>AlreadyRecorded</c> in the other is worse than the prose-only
/// body D-37 replaced, because a client would trust it. The factory is the only place the projection
/// happens; <c>TapOutcomeContractTests</c> asserts it holds for every declared member, and
/// <c>TapFlowTests</c> re-asserts it on every response the real service returns.
/// </para>
///
/// <para>
/// <b>Person-agnostic (ADR-015 D-99).</b> <see cref="Result"/> is the v2 shape, because only it can hold a
/// personnel record. The API boundary picks the family the client asked for: v2 as is, or v1 through a
/// fail-closed mapper that answers <c>CardNotFound</c> for any personnel record. The service has already
/// applied that rule itself on the no-header path; the mapper is the backstop.
/// </para>
/// </summary>
public record TapResponse(TapOutcome Outcome, TapResultV2 Result)
{
    public static TapResponse For(
        TapOutcome outcome, bool success, string message, AttendanceDtoV2? record, DateTime serverTime) =>
        new(outcome, new TapResultV2(success, message, record, outcome.ToString(), serverTime));
}

/// <summary>
/// The override's decision, plus the body the SPA sees. An admin route, so it answers v2 directly and
/// there is no v1 mapper behind it (ADR-015 D-99): the SPA ships with the server.
/// </summary>
public record ManualResponse(ManualOutcome Outcome, TapResultV2 Result)
{
    public static ManualResponse For(
        ManualOutcome outcome, bool success, string message, AttendanceDtoV2? record, DateTime serverTime) =>
        new(outcome, new TapResultV2(success, message, record, outcome.ToString(), serverTime));
}

/// <summary>
/// One row of a batch, paired with where it came from in the request (Phase 4d, D-31).
///
/// <para>
/// It carries a whole <see cref="TapResponse"/> rather than a token, so the row a batch produces and
/// the row the single endpoint produces are literally the same object — the controller applies the
/// same outcome→status map to both, and there is no second projection to drift.
/// </para>
/// </summary>
public record TapBatchRow(int Index, string? DeviceTapId, TapResponse Response);

/// <summary>
/// What one call to <c>POST /attendance/tap/batch</c> did.
/// </summary>
/// <param name="Refusal">
/// Non-null only when the batch was refused as a whole — today that is
/// <see cref="TapOutcome.BatchTooLarge"/> and nothing else. <see cref="Rows"/> is then empty and
/// <b>nothing was written</b>. Null on every well-formed batch, including an empty one.
/// </param>
/// <param name="Rows">
/// One entry per submitted tap, in the request's array order. The <em>processing</em> order was
/// ascending <c>tappedAt</c>; that is not observable here and does not need to be.
/// </param>
public record TapBatchResponse(
    TapResponse? Refusal, IReadOnlyList<TapBatchRow> Rows, DateTime ServerTime);

/// <summary>Technical Plan §6.4 — RFID capture and organizer override.</summary>
public interface IAttendanceService
{
    /// <summary>
    /// §6.4 <c>GET /attendance</c> — the back-office read, paged.
    ///
    /// <para>
    /// <b>Not to be confused with <c>GET /attendance/live/{eventId}</c>, which shares this controller
    /// and must never be wrapped in a <see cref="PagedResult{T}"/>.</b> That one pages by cursor and
    /// its shape is frozen published contract (D-29/D-30/D-42) that a mobile client polls today.
    /// </para>
    ///
    /// <para>
    /// Ordered newest check-in first, then by <c>Id</c>. The tiebreaker matters more here than
    /// anywhere else in this API: <c>CheckInAt</c> is <em>nullable</em> and every <c>Absent</c> row
    /// materialized at event close has it null, so a whole event's absentees sort as one
    /// indistinguishable block that SQL Server may return in a different order on every query.
    /// </para>
    ///
    /// <para>
    /// <paramref name="search"/> carries Live Attendance's three text filters (QA Q7). They narrow the
    /// same queryable the count and the page are built from, so the total always describes the
    /// filtered rows. Null means no text filter. A non-blank <see cref="AttendanceListSearch.CardUid"/>
    /// that normalizes to nothing is refused with <see cref="ArgumentException"/> rather than read as
    /// match-everything — the HTTP boundary rejects it first with a 400, so reaching the throw means a
    /// non-HTTP caller skipped that check.
    /// </para>
    ///
    /// <para>
    /// <b>Personnel rows are listed too, as v2 records (ADR-015 D-99, D-101).</b> The text filters read
    /// the student's own columns, so a personnel row drops out of any search that sets one.
    /// </para>
    /// </summary>
    Task<PagedResult<AttendanceDtoV2>> ListAsync(
        Guid? eventId, Guid? studentId, string? status, PageRequest page,
        AttendanceListSearch? search = null, CancellationToken ct = default);

    /// <summary>
    /// Every row <see cref="ListAsync"/> would return for one event and <paramref name="search"/>, across all
    /// pages, in one query and the same order — the Live Attendance CSV export.
    ///
    /// <para>
    /// <b>One query, never a page walk.</b> On an <c>Open</c> event taps keep arriving, and an offset walk
    /// over a moving set skips or repeats rows; a single read is one consistent statement. The event's
    /// existence and tenancy are the caller's to check first — an unknown id answers an empty list here.
    /// A <see cref="AttendanceListSearch.CardUid"/> that normalizes to nothing throws
    /// <see cref="ArgumentException"/>, exactly as on <see cref="ListAsync"/>.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<AttendanceDtoV2>> ListForExportAsync(
        Guid eventId, AttendanceListSearch? search, CancellationToken ct = default);

    /// <summary>
    /// The capture workflow, kept whole: resolve UID → validate the event window → idempotency
    /// check on <c>DeviceTapId</c> → upsert → compute Present/Late. Deliberately not decomposed
    /// behind a repository — the steps are one transaction's worth of decision-making.
    /// </summary>
    Task<TapResponse> TapAsync(TapRequest request, CancellationToken ct = default);

    /// <summary>
    /// <inheritdoc cref="TapAsync(TapRequest, CancellationToken)" path="/summary"/>
    /// <para>
    /// <paramref name="capabilities"/> is what the client declared at the boundary (ADR-015 D-100). The
    /// overload without it is <see cref="CaptureCapabilities.None"/>: today's v1 client.
    /// </para>
    /// </summary>
    Task<TapResponse> TapAsync(
        TapRequest request, CaptureCapabilities capabilities, CancellationToken ct = default);

    /// <summary>
    /// §8.2's offline queue flush: many taps, one request, each one decided by
    /// <see cref="TapAsync(TapRequest, CaptureCapabilities, CancellationToken)"/> itself.
    ///
    /// <para>
    /// <b>The implementation may not contain a second copy of the tap rules, and that is a hard
    /// constraint rather than a preference.</b> This codebase has been bitten twice by a duplicated
    /// write path — <c>ManualAsync</c> shipped as an undefended copy of the read-then-write, and
    /// <c>FindByEventStudentAsync</c>/<c>SaveNewRecordAsync</c> exist so it could not happen a third
    /// time. A batch endpoint that re-derived "is this a check-out?" or "is this a duplicate?" would be
    /// the third, on the busiest path in the system, and the divergence would show up as two clients
    /// getting different answers for the same tap.
    /// </para>
    /// </summary>
    Task<TapBatchResponse> TapBatchAsync(TapBatchRequest request, CancellationToken ct = default);

    /// <summary>
    /// <inheritdoc cref="TapBatchAsync(TapBatchRequest, CancellationToken)" path="/summary"/>
    /// <para>The declared capabilities apply to every row (ADR-015 D-100).</para>
    /// </summary>
    Task<TapBatchResponse> TapBatchAsync(
        TapBatchRequest request, CaptureCapabilities capabilities, CancellationToken ct = default);

    Task<ManualResponse> ManualAsync(
        Guid eventId, Guid studentId, string status, string? notes, CancellationToken ct = default);

    /// <summary>
    /// The organizer override for either population (ADR-015 D-99). Exactly one of
    /// <paramref name="studentId"/> and <paramref name="personnelId"/> names the subject; anything else
    /// is <see cref="ManualOutcome.PersonRequired"/>. Personnel are held to D-95's refusals, subject to its
    /// closed-event rule.
    /// </summary>
    Task<ManualResponse> ManualAsync(
        Guid eventId, Guid? studentId, Guid? personnelId, string status, string? notes,
        CancellationToken ct = default);
}
