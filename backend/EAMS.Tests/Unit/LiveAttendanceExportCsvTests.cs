using System.Text;
using EAMS.Api.Reports;
using EAMS.Application.Abstractions;
using EAMS.Application.Dtos;
using EAMS.Domain;
using Xunit;

namespace EAMS.Tests.Unit;

/// <summary>
/// The two Live Attendance writers on their own: columns per mode, population-aware cells, formula
/// neutralising, BOM and CRLF, and the scans file's serials written untouched.
/// </summary>
public class LiveAttendanceExportCsvTests
{
    private static readonly DateTime CheckIn = new(2026, 11, 30, 23, 45, 3, 789, DateTimeKind.Utc);

    private static AttendanceDtoV2 StudentRow(string name = "Maria Reyes Santos", DateTime? checkIn = null,
        DateTime? checkOut = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, "2023-0001", checkIn ?? CheckIn, checkOut,
            AttendanceStatus.Present, CaptureMethod.Rfid, AttendeePersonType.Student, null, null, null);

    private static AttendanceDtoV2 PersonnelRow() =>
        new(Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null,
            AttendanceStatus.Absent, CaptureMethod.Import, AttendeePersonType.Personnel, Guid.NewGuid(),
            "EMP-0001", "Jose P Rizal");

    [Fact]
    public void LiveAttendance_header_has_Time_Out_only_for_TimeInOut()
    {
        Assert.Equal(["Type", "ID No.", "Name", "Check-in (PHT)", "Status", "Method"],
            LiveAttendanceCsv.HeaderFor(AttendanceMode.Single));
        Assert.Equal(["Type", "ID No.", "Name", "Check-in (PHT)", "Time Out (PHT)", "Status", "Method"],
            LiveAttendanceCsv.HeaderFor(AttendanceMode.TimeInOut));
    }

    [Fact]
    public void LiveAttendance_rows_read_each_populations_own_number_and_name_and_leave_blanks_empty()
    {
        var text = LiveAttendanceCsv.WriteText(AttendanceMode.TimeInOut,
            [StudentRow(checkOut: CheckIn.AddHours(2)), PersonnelRow()]);

        Assert.Equal(
            "\"Type\",\"ID No.\",\"Name\",\"Check-in (PHT)\",\"Time Out (PHT)\",\"Status\",\"Method\"\r\n" +
            "\"Student\",\"2023-0001\",\"Maria Reyes Santos\",\"2026-12-01 07:45:03\",\"2026-12-01 09:45:03\",\"Present\",\"Rfid\"\r\n" +
            "\"Personnel\",\"EMP-0001\",\"Jose P Rizal\",\"\",\"\",\"Absent\",\"Import\"\r\n",
            text);
    }

    [Theory]
    [InlineData("=SUM(A1)", "\"'=SUM(A1)\"")]
    [InlineData("+63 912", "\"'+63 912\"")]
    [InlineData("-dela Cruz", "\"'-dela Cruz\"")]
    [InlineData("@me", "\"'@me\"")]
    public void LiveAttendance_neutralises_a_formula_name(string name, string cell)
    {
        var text = LiveAttendanceCsv.WriteText(AttendanceMode.Single, [StudentRow(name)]);

        Assert.Contains("," + cell + ",", text);
    }

    [Fact]
    public void LiveAttendance_file_starts_with_a_utf8_bom_and_keeps_non_ascii_names()
    {
        var bytes = LiveAttendanceCsv.Write(AttendanceMode.Single, [StudentRow("Niño Peñaflorida")]);

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Contains("Niño Peñaflorida", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public void LiveAttendance_file_name_dates_the_event_in_Manila()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var ev = new EventDto(id, "Convocation", null, null,
            new DateTime(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc), new DateTime(2026, 12, 1, 2, 30, 0, DateTimeKind.Utc),
            AttendanceMode.Single, 15, false, EventStatus.Open, false, null, null);

        Assert.Equal("EAMS-live-attendance-2026-12-01-11111111222233334444555555555555.csv",
            LiveAttendanceCsv.FileNameFor(ev));
        Assert.Equal("EAMS-unrecognised-scans-2026-12-01-11111111222233334444555555555555.csv",
            UnrecognisedScansCsv.FileNameFor(ev));
    }

    [Fact]
    public void Scans_file_writes_the_serial_untouched_and_labels_the_reason_as_the_panel_does()
    {
        var log = new EventScanLogDto(Guid.NewGuid(), 2, 2,
        [
            new EventScanDto("0012503326", CheckIn, CheckIn.AddSeconds(4), "t1", null, "CardNotFound", "Found",
                null, null),
            new EventScanDto("05D4E5F6", CheckIn, CheckIn, "t2", null, "CardNotFound", null, Guid.NewGuid(),
                ScanLog.PersonnelClientNotCapableReason),
        ]);

        var text = UnrecognisedScansCsv.WriteText(log);

        Assert.Equal(
            "\"Card\",\"Scanned (PHT)\",\"Recorded (PHT)\",\"Outcome\",\"Reason\",\"Device said\"\r\n" +
            "\"0012503326\",\"2026-12-01 07:45:03\",\"2026-12-01 07:45:07\",\"CardNotFound\",\"\",\"Found\"\r\n" +
            "\"05D4E5F6\",\"2026-12-01 07:45:03\",\"2026-12-01 07:45:03\",\"CardNotFound\",\"Personnel card, tapped on an outdated app\",\"\"\r\n",
            text);
    }

    // "Device said" is written by the capture device, and an unknown reason code is passed through as
    // sent — neither came from an operator, so both must be neutralised like a roster name.
    [Fact]
    public void Scans_file_neutralises_a_formula_in_device_written_cells()
    {
        var log = new EventScanLogDto(Guid.NewGuid(), 1, 1,
        [
            new EventScanDto("0012503326", CheckIn, CheckIn, "t1", null, "CardNotFound", "=cmd|' /C calc'!A0",
                null, "@SUM(1)"),
        ]);

        var row = UnrecognisedScansCsv.WriteText(log).Split("\r\n")[1];

        Assert.Equal(
            "\"0012503326\",\"2026-12-01 07:45:03\",\"2026-12-01 07:45:03\",\"CardNotFound\",\"'@SUM(1)\",\"'=cmd|' /C calc'!A0\"",
            row);
    }

    [Fact]
    public void Scans_reason_label_passes_an_unknown_code_through_verbatim()
    {
        Assert.Equal("", UnrecognisedScansCsv.ReasonLabel(null));
        Assert.Equal("SomethingNew", UnrecognisedScansCsv.ReasonLabel("SomethingNew"));
    }
}
