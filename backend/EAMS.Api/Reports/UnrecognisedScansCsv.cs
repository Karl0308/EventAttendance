using System.Text;
using EAMS.Application.Abstractions;
using EAMS.Application.Dtos;

namespace EAMS.Api.Reports;

/// <summary>
/// The event page's "Unrecognised scans" table as a CSV (EventsModuleEnhancement Task 1, the separate
/// export): every scan <c>GET /events/{id}/scans</c> returns, in its order (most recent first), under the
/// panel's column labels. Conventions and Philippine-time rule as <see cref="LiveAttendanceCsv"/>.
///
/// <para>
/// <b>Card serials are written exactly as stored — a quoted text cell, nothing added.</b> That is what the
/// existing writers already do with card UIDs (<see cref="StudentCsv"/>'s RFID column, <see cref="PersonnelCsv"/>):
/// the quotes keep the leading zeros in the file itself. Whether Excel then strips them when it opens a
/// CSV is the open question on MDVault #613 and is deliberately not answered here with a new convention
/// (no <c>="…"</c> wrapper, no apostrophe).
/// </para>
///
/// <para>
/// The panel shows the recorded time as a tooltip and a reason under the outcome; a file has no tooltips,
/// so each gets its own column. The reason is printed the way the panel prints it — the known code's
/// label, an unknown code verbatim (<c>describeScanReason</c>).
/// </para>
/// </summary>
internal static class UnrecognisedScansCsv
{
    internal const string ContentType = EventReportCsv.ContentType;

    internal const string FileNamePrefix = "EAMS-unrecognised-scans";

    /// <summary>The one reason code the panel labels (<c>scanReasons.ts</c>, ADR-015 D-100).</summary>
    internal const string PersonnelClientNotCapableLabel = "Personnel card, tapped on an outdated app";

    internal static readonly string[] Header =
    [
        "Card", PhilippineTime.Heading("Scanned"), PhilippineTime.Heading("Recorded"),
        "Outcome", "Reason", "Device said",
    ];

    /// <summary><c>EAMS-unrecognised-scans-{startDate}-{eventId:N}.csv</c>, dated in Manila as <see cref="LiveAttendanceCsv.FileNameFor"/>.</summary>
    internal static string FileNameFor(EventDto ev) =>
        $"{FileNamePrefix}-{PhilippineTime.Date(ev.StartAt)}-{ev.Id:N}.csv";

    internal static byte[] Write(EventScanLogDto log) => CsvFile.WithBom(WriteText(log));

    internal static string WriteText(EventScanLogDto log)
    {
        var csv = new StringBuilder();
        CsvFile.Record(csv, Header);

        foreach (var s in log.Scans)
        {
            CsvFile.Record(csv,
                s.CardUid,
                PhilippineTime.Format(s.ScannedAt),
                PhilippineTime.Format(s.RecordedAt),
                s.ServerOutcome,
                ReasonLabel(s.Reason),
                s.LocalOutcome ?? "");
        }

        return csv.ToString();
    }

    internal static string ReasonLabel(string? reason) => reason switch
    {
        null => "",
        ScanLog.PersonnelClientNotCapableReason => PersonnelClientNotCapableLabel,
        _ => reason,
    };
}
