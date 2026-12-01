// EventsModuleEnhancement Task 1 — the two CSV exports on the event screen, in a real browser.
//
// The vitest suite (test/liveAttendanceExport.test.tsx) pins the request and stubs the anchor click.
// This spec is the half jsdom cannot reach: the click becomes a real browser download, saved under the
// server's Content-Disposition name, holding the bytes the server sent.
//
// AC1 "A download button is clearly visible in the Live Attendance section."
//     -> should_show_the_export_beside_mark_present_by_hand
// AC2/AC3 "Filtering the table by 'Personnel' and clicking export results in a CSV containing only
//     personnel data." The server does the narrowing (EAMS.Tests LiveAttendanceExportApiTests); this pins
//     that the browser asks for it and saves what comes back.
//     -> should_download_the_personnel_filtered_file_under_the_server_name
// Requirement "a separate export for the Unrecognised scans table"
//     -> should_download_the_unrecognised_scans_file

import { readFile } from "node:fs/promises";

import { expect, test } from "./support/mockApi";

const EVENT_ID = "33333333-3333-4333-8333-333333333333";
const ROWS = 2;
const GRANTS = ["events.read", "attendance.read", "attendance.write"] as const;

const ATTENDANCE_BUTTON = /^Export CSV \(live attendance\)$/;
const SCANS_BUTTON = /^Export CSV \(unrecognised scans\)$/;
const ATTENDANCE_FILE = `EAMS-live-attendance-2026-09-01-${EVENT_ID}.csv`;
const SCANS_FILE = `EAMS-unrecognised-scans-2026-09-01-${EVENT_ID}.csv`;
const CSV_TYPE = "text/csv; charset=utf-8";
const PERSONNEL_CSV =
  "Type,ID No.,Name,Check-in (PHT),Status,Method\r\nPersonnel,P-0001,Dela Cruz Ana,2026-09-01 09:30:00,Present,Rfid\r\n";
const SCANS_CSV =
  "Card,Scanned (PHT),Recorded (PHT),Outcome,Reason,Device said\r\n0012503326,2026-09-01 09:31:00,2026-09-01 09:31:04,CardNotFound,,\r\n";

test.use({ grants: [...GRANTS] });

const attendanceRow = (n: number) => ({
  id: `attendance-${n}`,
  eventId: EVENT_ID,
  studentId: `student-${n}`,
  studentName: `Person ${n}`,
  studentNumber: `2026-${String(n).padStart(5, "0")}`,
  checkInAt: "2026-09-01T01:30:00Z",
  checkOutAt: null,
  status: "Present",
  captureMethod: "Rfid",
  personType: "Student",
  personnelId: null,
  personnelNumber: null,
  personnelName: null,
});

test.beforeEach(async ({ api }) => {
  api.on(`GET /events/${EVENT_ID}`, {
    json: {
      id: EVENT_ID, name: "Foundation Day", description: null, location: "Gym", requireRegistration: false,
      startAt: "2026-09-01T01:00:00Z", endAt: "2026-09-01T05:00:00Z", attendanceMode: "Single",
      graceMinutes: 15, status: "Closed", issuesCertificates: false,
    },
  });
  api.on(`GET /events/${EVENT_ID}/summary`, {
    json: {
      eventId: EVENT_ID, eventName: "Foundation Day", expected: ROWS, expectedStudents: ROWS,
      expectedPersonnel: 0, present: ROWS, late: 0, absent: 0, excused: 0, unexpected: 0, attendanceRate: 1,
    },
  });
  api.on(`GET /events/${EVENT_ID}/attendees`, {
    json: {
      eventId: EVENT_ID, status: "Frozen", isFrozen: true, expected: ROWS, groups: [], students: [],
      definitions: [], expectedStudents: ROWS, expectedPersonnel: 0, expectedSource: "Audience",
      expectedPersonnelSource: "Audience", preRegistration: null,
    },
  });
  api.on(`GET /events/${EVENT_ID}/scans`, {
    json: { eventId: EVENT_ID, totalScans: 0, distinctCards: 0, scans: [] },
  });
  api.on(`GET /events/${EVENT_ID}/attendance-codes`, { json: [] });
  api.on("GET /pre-registration/sessions", { json: [] });
  api.on("GET /attendance", (request) => {
    const page = Number(request.query.get("page"));
    const pageSize = Number(request.query.get("pageSize"));
    const items = Array.from({ length: Math.min(ROWS, pageSize) }, (_, i) => attendanceRow(i + 1));
    return { json: { items, page, pageSize, total: ROWS, hasMore: false } };
  });
  api.on("GET /attendance/export.csv", {
    body: PERSONNEL_CSV,
    headers: { "content-type": CSV_TYPE, "content-disposition": `attachment; filename=${ATTENDANCE_FILE}` },
  });
  api.on(`GET /events/${EVENT_ID}/scans/export.csv`, {
    body: SCANS_CSV,
    headers: { "content-type": CSV_TYPE, "content-disposition": `attachment; filename=${SCANS_FILE}` },
  });
});

test.describe("Task 1: Live Attendance CSV export", () => {
  test("should_show_the_export_beside_mark_present_by_hand", async ({ page }) => {
    await page.goto(`/events/${EVENT_ID}`);

    const exportButton = page.getByRole("button", { name: ATTENDANCE_BUTTON });
    await expect(exportButton).toBeVisible();
    await expect(exportButton).toBeEnabled();

    // "Beside": both sit in the one heading row, on the same line.
    const markPresent = page.getByRole("button", { name: /mark present by hand/i });
    await expect(markPresent).toBeVisible();
    const [exportBox, markBox] = [await exportButton.boundingBox(), await markPresent.boundingBox()];
    expect(exportBox, "export button has no layout box").not.toBeNull();
    expect(markBox, "mark-present button has no layout box").not.toBeNull();
    if (exportBox !== null && markBox !== null) {
      expect(Math.abs(exportBox.y - markBox.y)).toBeLessThan(markBox.height);
    }
  });

  test("should_download_the_personnel_filtered_file_under_the_server_name", async ({ page, api }) => {
    await page.goto(`/events/${EVENT_ID}`);

    await page.getByRole("combobox", { name: /show/i }).click();
    await page.getByRole("option", { name: "Personnel" }).click();
    // The grid re-reads with the settled filter before the export can carry it.
    await expect
      .poll(() => api.seen("GET /attendance").some((r) => r.query.get("personType") === "Personnel"))
      .toBe(true);

    const downloading = page.waitForEvent("download");
    await page.getByRole("button", { name: ATTENDANCE_BUTTON }).click();
    const download = await downloading;

    const [sent] = api.seen("GET /attendance/export.csv");
    expect(sent, "no export request reached the API").toBeDefined();
    expect(sent?.query.get("eventId")).toBe(EVENT_ID);
    expect(sent?.query.get("personType")).toBe("Personnel");
    expect(sent?.query.has("page")).toBe(false);
    expect(sent?.query.has("pageSize")).toBe(false);

    expect(download.suggestedFilename()).toBe(ATTENDANCE_FILE);
    const path = await download.path();
    expect(await readFile(path, "utf8")).toBe(PERSONNEL_CSV);
  });

  test("should_download_the_unrecognised_scans_file", async ({ page, api }) => {
    await page.goto(`/events/${EVENT_ID}`);

    const downloading = page.waitForEvent("download");
    await page.getByRole("button", { name: SCANS_BUTTON }).click();
    const download = await downloading;

    expect(api.seen(`GET /events/${EVENT_ID}/scans/export.csv`)).toHaveLength(1);
    expect(download.suggestedFilename()).toBe(SCANS_FILE);
    expect(await readFile(await download.path(), "utf8")).toBe(SCANS_CSV);
  });
});
