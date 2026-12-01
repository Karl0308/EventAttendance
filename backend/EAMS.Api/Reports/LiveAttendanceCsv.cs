using System.Text;
using EAMS.Application.Dtos;
using EAMS.Domain;

namespace EAMS.Api.Reports;

/// <summary>
/// The Live Attendance grid as a CSV (EventsModuleEnhancement Task 1): the rows <c>GET /attendance</c> would
/// list for the same event and filters, every page of them, in the grid's order, under the grid's column
/// labels.
///
/// <para>
/// <b>Same conventions as every other export</b> — <see cref="EventReportCsv.Cell"/>'s formula-injection
/// neutralising and always-quoted cells, CRLF records, UTF-8 with a BOM — so the files cannot disagree
/// about how a <c>Dela Cruz</c> or a leading <c>=</c> is written.
/// </para>
///
/// <para>
/// <b>The one difference: times are Philippine time</b> (<see cref="PhilippineTime"/>, JJ D2), written with
/// the date and to the second, because this file is "the screen state" and the screen shows local time.
/// The headings say <c>(PHT)</c>. The event report keeps UTC; that is deliberate and untouched.
/// </para>
///
/// <para>
/// A cell the grid shows as "—" (no number, no name, no check-in yet) is empty here: a dash in a
/// spreadsheet is text pretending to be a value, and a leading <c>-</c> is a formula trigger besides.
/// </para>
/// </summary>
internal static class LiveAttendanceCsv
{
    internal const string ContentType = EventReportCsv.ContentType;

    internal const string FileNamePrefix = "EAMS-live-attendance";

    /// <summary>The grid's labels for <see cref="AttendanceDtoV2.PersonType"/> (<c>PERSON_TYPE_LABEL</c>).</summary>
    internal const string StudentLabel = "Student";
    internal const string PersonnelLabel = "Personnel";

    internal static readonly string CheckInHeading = PhilippineTime.Heading("Check-in");
    internal static readonly string TimeOutHeading = PhilippineTime.Heading("Time Out");

    /// <summary>
    /// The grid's columns in the grid's order. Time Out exists only on a <c>TimeInOut</c> event, exactly as
    /// the grid adds it only there (QA: a Single event's grid keeps its five columns).
    /// </summary>
    internal static string[] HeaderFor(string attendanceMode) =>
        attendanceMode == AttendanceMode.TimeInOut
            ? ["Type", "ID No.", "Name", CheckInHeading, TimeOutHeading, "Status", "Method"]
            : ["Type", "ID No.", "Name", CheckInHeading, "Status", "Method"];

    /// <summary>
    /// <c>EAMS-live-attendance-{startDate}-{eventId:N}.csv</c>, the shape of
    /// <see cref="EventReportCsv.FileNameFor"/>. The date is the event's start date <b>in Manila</b>, the
    /// same zone as the times inside the file — an event starting at 07:00 on 1 December is not filed under
    /// 30 November.
    /// </summary>
    internal static string FileNameFor(EventDto ev) =>
        $"{FileNamePrefix}-{PhilippineTime.Date(ev.StartAt)}-{ev.Id:N}.csv";

    /// <summary>The whole file, BOM included.</summary>
    internal static byte[] Write(string attendanceMode, IReadOnlyList<AttendanceDtoV2> rows) =>
        CsvFile.WithBom(WriteText(attendanceMode, rows));

    /// <summary>The file's text, without the BOM.</summary>
    internal static string WriteText(string attendanceMode, IReadOnlyList<AttendanceDtoV2> rows)
    {
        var timeInOut = attendanceMode == AttendanceMode.TimeInOut;
        var csv = new StringBuilder();
        CsvFile.Record(csv, HeaderFor(attendanceMode));

        foreach (var r in rows)
        {
            var personnel = r.PersonType == AttendeePersonType.Personnel;
            var type = personnel ? PersonnelLabel : StudentLabel;
            var number = (personnel ? r.PersonnelNumber : r.StudentNumber) ?? "";
            var name = (personnel ? r.PersonnelName : r.StudentName) ?? "";
            var checkIn = r.CheckInAt is { } inAt ? PhilippineTime.Format(inAt) : "";

            if (timeInOut)
            {
                var checkOut = r.CheckOutAt is { } outAt ? PhilippineTime.Format(outAt) : "";
                CsvFile.Record(csv, type, number, name, checkIn, checkOut, r.Status, r.CaptureMethod);
            }
            else
            {
                CsvFile.Record(csv, type, number, name, checkIn, r.Status, r.CaptureMethod);
            }
        }

        return csv.ToString();
    }
}

/// <summary>
/// The record and encoding half of the Live Attendance exports, over <see cref="EventReportCsv.Cell"/>. The
/// older writers each carry their own copy of these two helpers; these two new writers share one rather
/// than adding two more copies.
/// </summary>
internal static class CsvFile
{
    private static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    internal static void Record(StringBuilder csv, params string[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) csv.Append(',');
            csv.Append(EventReportCsv.Cell(cells[i]));
        }
        csv.Append("\r\n");
    }

    internal static byte[] WithBom(string text)
    {
        var preamble = Utf8WithBom.GetPreamble();
        var body = Utf8WithBom.GetBytes(text);
        var file = new byte[preamble.Length + body.Length];
        preamble.CopyTo(file, 0);
        body.CopyTo(file, preamble.Length);
        return file;
    }
}
