/** @vitest-environment happy-dom */

// The two CSV exports on the event screen — Live Attendance and Unrecognised scans (client doc
// "EventsModuleEnhancement", Task 1 "Export Attendee List").
//
// ---------------------------------------------------------------------------------------------
// AC -> NAMED TEST
// ---------------------------------------------------------------------------------------------
//
// AC1 "A download button is clearly visible in the Live Attendance section."
//     -> "AC1: the Export CSV button sits beside Mark present by hand ..." and
//        "AC1: a read-only viewer sees the export too (D1) ..."
// AC2 "The file contains rows matching the current screen state."
//     -> "AC2: the export carries exactly the filters the grid read carries" (same values, no paging)
// AC3 "Filtering by 'Personnel' and exporting results in a CSV containing only personnel data."
//     -> "AC3: filtering Show = Personnel exports with personType=Personnel and no paging params"
//        (the server does the narrowing; this pins that the client asks for it)
// AC4 "No data is lost during large exports." is a server property (one unpaged query); the client half
//     is "sends no page / pageSize" above, and the double-click guard below.
//
// The backend routes are built in parallel; every reply here is a stub of the agreed contract.
//
// Fake timers for the filter debounce, as `liveAttendanceFilters.test.tsx` explains.

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";

import EventDetail from "../src/pages/EventDetail";
import AuthProvider from "../src/components/AuthProvider";
import { beginSession, resetSessionForTests } from "../src/authSession";
import type { AuthUser } from "../src/types";

const EVENT_ID = "11111111-1111-4111-8111-111111111111";
const FILTER_SETTLE_MS = 300;

const ATTENDANCE_EXPORT_PATH = "/api/v1/attendance/export.csv";
const SCANS_EXPORT_PATH = `/api/v1/events/${EVENT_ID}/scans/export.csv`;
const ATTENDANCE_BUTTON = /^Export CSV \(live attendance\)$/;
const SCANS_BUTTON = /^Export CSV \(unrecognised scans\)$/;

/** Mirrors `ATTENDANCE_CSV_FALLBACK_FILENAME` / `EVENT_SCANS_CSV_FALLBACK_FILENAME` in `src/api.ts`. */
const ATTENDANCE_FALLBACK = "EAMS-live-attendance.csv";
const SCANS_FALLBACK = "EAMS-unrecognised-scans.csv";

const user = (...permissions: string[]): AuthUser => ({
  id: "11111111-1111-1111-1111-111111111111",
  schoolId: "22222222-2222-2222-2222-222222222222",
  email: "registrar@usa.edu.ph",
  fullName: "Reg Istrar",
  permissions,
});
const VIEWER = user("events.read", "attendance.read");
const OPERATOR = user("events.read", "attendance.read", "attendance.write");

const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

const problem = (status: number, detail: string) =>
  new Response(JSON.stringify({ type: "about:blank", title: "Refused", status, detail }), {
    status,
    headers: { "Content-Type": "application/problem+json" },
  });

const csv = (disposition: string | undefined) =>
  new Response("﻿Type,ID No.,Name\r\nStudent,2026-00001,Ann\r\n", {
    status: 200,
    headers: {
      "Content-Type": "text/csv; charset=utf-8",
      ...(disposition === undefined ? {} : { "Content-Disposition": disposition }),
    },
  });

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

const ROWS = 3;

let asked: URL[] = [];
let attendanceExportReply: () => Response | Promise<Response>;
let scansExportReply: () => Response | Promise<Response>;

function serve() {
  vi.stubGlobal("fetch", (input: RequestInfo | URL) => {
    const url = new URL(String(input), "http://localhost");
    asked.push(url);
    const path = url.pathname;

    if (path === ATTENDANCE_EXPORT_PATH) return Promise.resolve(attendanceExportReply());
    if (path === SCANS_EXPORT_PATH) return Promise.resolve(scansExportReply());
    if (path === `/api/v1/events/${EVENT_ID}/summary`) {
      return Promise.resolve(
        json(200, {
          eventId: EVENT_ID, eventName: "Foundation Day", expected: ROWS, expectedStudents: ROWS,
          expectedPersonnel: 0, present: ROWS, late: 0, absent: 0, excused: 0, unexpected: 0,
          attendanceRate: 1,
        }),
      );
    }
    if (path === `/api/v1/events/${EVENT_ID}/attendees`) {
      return Promise.resolve(
        json(200, {
          eventId: EVENT_ID, status: "Frozen", isFrozen: true, expected: ROWS, groups: [], students: [],
          definitions: [], expectedStudents: ROWS, expectedPersonnel: 0, expectedSource: "Audience",
          expectedPersonnelSource: "Audience", preRegistration: null,
        }),
      );
    }
    if (path === `/api/v1/events/${EVENT_ID}/scans`) {
      return Promise.resolve(
        json(200, { eventId: EVENT_ID, totalScans: 0, distinctCards: 0, scans: [] }),
      );
    }
    if (path === `/api/v1/events/${EVENT_ID}/attendance-codes`) return Promise.resolve(json(200, []));
    if (path === "/api/v1/pre-registration/sessions") return Promise.resolve(json(200, []));
    if (path === `/api/v1/events/${EVENT_ID}`) {
      return Promise.resolve(
        json(200, {
          id: EVENT_ID, name: "Foundation Day", description: null, location: "Gym",
          requireRegistration: false, startAt: "2026-09-01T01:00:00Z", endAt: "2026-09-01T05:00:00Z",
          attendanceMode: "Single", graceMinutes: 15, status: "Closed", issuesCertificates: false,
        }),
      );
    }
    if (path === "/api/v1/attendance") {
      const page = Number(url.searchParams.get("page"));
      const pageSize = Number(url.searchParams.get("pageSize"));
      const items = Array.from({ length: Math.min(ROWS, pageSize) }, (_, i) => attendanceRow(i + 1));
      return Promise.resolve(json(200, { items, page, pageSize, total: ROWS, hasMore: false }));
    }
    throw new Error(`the event screen asked for something this stub does not serve: ${url.pathname}`);
  });
}

// `saveBlob`'s browser plumbing, which happy-dom lacks (the idiom `rosterTemplateDownload.test.tsx` uses).
let createObjectURL: ReturnType<typeof vi.fn>;
let appendChildSpy: ReturnType<typeof vi.spyOn>;
const savedAs = (): string | undefined =>
  (appendChildSpy.mock.calls.at(-1)?.[0] as HTMLAnchorElement | undefined)?.download;

function stubDownloadPlumbing() {
  createObjectURL = vi.fn(() => "blob:mock-url");
  (URL as unknown as { createObjectURL: typeof createObjectURL }).createObjectURL = createObjectURL;
  (URL as unknown as { revokeObjectURL: () => void }).revokeObjectURL = vi.fn();
  appendChildSpy = vi.spyOn(document.body, "appendChild");
  vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
}

async function show() {
  render(
    <MemoryRouter initialEntries={[`/events/${EVENT_ID}`]}>
      <AuthProvider>
        <Routes>
          <Route path="/events/:id" element={<EventDetail />} />
        </Routes>
      </AuthProvider>
    </MemoryRouter>,
  );
  await act(async () => {});
}

const settle = () =>
  act(async () => {
    await vi.advanceTimersByTimeAsync(FILTER_SETTLE_MS);
  });
const flush = () => act(async () => {});

const exportRequests = () => asked.filter((u) => u.pathname === ATTENDANCE_EXPORT_PATH);
const scansExportRequests = () => asked.filter((u) => u.pathname === SCANS_EXPORT_PATH);
const attendanceExportButton = () => screen.getByRole("button", { name: ATTENDANCE_BUTTON });
const pageText = () => document.body.textContent ?? "";

async function chooseShow(label: "All" | "Students" | "Personnel") {
  fireEvent.mouseDown(screen.getByRole("combobox", { name: /show/i }));
  fireEvent.click(within(screen.getByRole("listbox")).getByText(label));
  await settle();
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  asked = [];
  attendanceExportReply = () => csv(`attachment; filename=EAMS-live-attendance-2026-09-01-${EVENT_ID}.csv`);
  scansExportReply = () => csv(`attachment; filename=EAMS-unrecognised-scans-2026-09-01-${EVENT_ID}.csv`);
  resetSessionForTests();
  beginSession("access-token-1", OPERATOR);
  window.sessionStorage.clear();
  stubDownloadPlumbing();
  serve();
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.useRealTimers();
  resetSessionForTests();
});

describe("AC1: the buttons are visible", () => {
  it("AC1: the Export CSV button sits beside Mark present by hand in the Live attendance heading row", async () => {
    await show();

    const mark = screen.getByRole("button", { name: /mark present by hand/i });
    const exportButton = attendanceExportButton();
    expect(exportButton.textContent).toMatch(/export csv/i);
    expect(exportButton.parentElement).toBe(mark.parentElement);
    expect(mark.parentElement?.textContent).toMatch(/Live attendance \(/);
  });

  it("AC1: a read-only viewer sees the export too (D1: same visibility as the grid)", async () => {
    resetSessionForTests();
    beginSession("access-token-1", VIEWER);
    await show();

    expect(screen.queryByRole("button", { name: /mark present by hand/i })).toBeNull();
    expect(attendanceExportButton()).toBeTruthy();
  });

  it("the unrecognised-scans table has its own export, named differently from the attendance one", async () => {
    await show();

    const scans = screen.getByRole("button", { name: SCANS_BUTTON });
    expect(scans).not.toBe(attendanceExportButton());
    expect(scans.getAttribute("aria-label")).not.toBe(attendanceExportButton().getAttribute("aria-label"));
    // Inside the scans card, not the attendance one.
    expect(within(scans.closest(".MuiCard-root") as HTMLElement).getByText("Unrecognised scans")).toBeTruthy();
  });

  it("both are real <button>s reachable by keyboard (not tabindex -1, not disabled at rest)", async () => {
    await show();
    for (const button of [attendanceExportButton(), screen.getByRole("button", { name: SCANS_BUTTON })]) {
      expect(button.tagName).toBe("BUTTON");
      expect(button.getAttribute("tabindex")).not.toBe("-1");
      expect((button as HTMLButtonElement).disabled).toBe(false);
    }
  });
});

describe("what the attendance export asks for", () => {
  it("AC3: filtering Show = Personnel exports with personType=Personnel and no paging params", async () => {
    await show();
    await chooseShow("Personnel");

    fireEvent.click(attendanceExportButton());
    await flush();

    expect(exportRequests()).toHaveLength(1);
    const q = exportRequests()[0].searchParams;
    expect(q.get("eventId")).toBe(EVENT_ID);
    expect(q.get("personType")).toBe("Personnel");
    expect(q.has("page")).toBe(false);
    expect(q.has("pageSize")).toBe(false);
  });

  it("AC2: the export carries exactly the filters the grid read carries", async () => {
    await show();
    await chooseShow("Personnel");
    fireEvent.change(screen.getByLabelText("ID number"), { target: { value: "2026-0" } });
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Ann" } });
    fireEvent.change(screen.getByLabelText("Card serial"), { target: { value: "04:A7" } });
    await settle();

    fireEvent.click(attendanceExportButton());
    await flush();

    const gridReads = asked.filter((u) => u.pathname === "/api/v1/attendance" && u.searchParams.get("pageSize") !== "1");
    const grid = gridReads[gridReads.length - 1].searchParams;
    const exported = exportRequests()[0].searchParams;
    for (const key of ["eventId", "studentNumber", "studentName", "cardUid", "personType"]) {
      expect(exported.get(key), key).toBe(grid.get(key));
    }
    expect(exported.get("cardUid")).toBe("04:A7"); // untouched, as the grid sends it
  });

  it("sends no filters at all when none are applied (everything the grid shows is everything exported)", async () => {
    await show();

    fireEvent.click(attendanceExportButton());
    await flush();

    const q = exportRequests()[0].searchParams;
    expect([...q.keys()]).toEqual(["eventId"]);
  });

  it("a filter still being typed (not yet settled onto the grid) is not in the file", async () => {
    await show();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Ann" } });
    // No settle: the grid has not applied it, so the file must not either.

    fireEvent.click(attendanceExportButton());
    await flush();

    expect(exportRequests()[0].searchParams.has("studentName")).toBe(false);
  });
});

describe("saving the file", () => {
  it("names the file from Content-Disposition", async () => {
    await show();

    fireEvent.click(attendanceExportButton());
    await flush();

    expect(createObjectURL).toHaveBeenCalledTimes(1);
    expect(savedAs()).toBe(`EAMS-live-attendance-2026-09-01-${EVENT_ID}.csv`);
  });

  it("falls back to the default filename when Content-Disposition is absent", async () => {
    attendanceExportReply = () => csv(undefined);
    scansExportReply = () => csv(undefined);
    await show();

    fireEvent.click(attendanceExportButton());
    await flush();
    expect(savedAs()).toBe(ATTENDANCE_FALLBACK);

    fireEvent.click(screen.getByRole("button", { name: SCANS_BUTTON }));
    await flush();
    expect(savedAs()).toBe(SCANS_FALLBACK);
  });

  it("starts one request on a double click, and shows a busy, disabled button meanwhile", async () => {
    let answer: ((r: Response) => void) | undefined;
    attendanceExportReply = () => new Promise<Response>((resolve) => (answer = resolve)) as never;
    await show();

    const button = attendanceExportButton();
    fireEvent.click(button);
    fireEvent.click(button);
    await flush();

    expect(exportRequests()).toHaveLength(1);
    expect((button as HTMLButtonElement).disabled).toBe(true);
    expect(button.getAttribute("aria-busy")).toBe("true");
    expect(button.textContent).toMatch(/exporting/i);

    answer?.(csv(`attachment; filename=EAMS-live-attendance-x.csv`));
    await flush();
    expect((attendanceExportButton() as HTMLButtonElement).disabled).toBe(false);
    expect(createObjectURL).toHaveBeenCalledTimes(1);
  });
});

describe("failures are shown, never swallowed", () => {
  it("a 4xx tells the user why and saves nothing", async () => {
    attendanceExportReply = () => problem(403, "You do not have permission to export attendance.");
    await show();

    fireEvent.click(attendanceExportButton());
    await flush();

    const alert = screen.getByRole("alert");
    expect(alert.textContent).toMatch(/permission to export attendance/i);
    expect(createObjectURL).not.toHaveBeenCalled();
    expect((attendanceExportButton() as HTMLButtonElement).disabled).toBe(false);
  });

  it("a network failure tells the user and saves nothing", async () => {
    attendanceExportReply = () => {
      throw new TypeError("Failed to fetch");
    };
    await show();

    fireEvent.click(attendanceExportButton());
    await flush();

    expect(screen.getByRole("alert").textContent).toMatch(/cannot reach the EAMS API|could not|network|connection/i);
    expect(createObjectURL).not.toHaveBeenCalled();
  });

  it("a failed scans export is shown the same way", async () => {
    scansExportReply = () => problem(404, "No event with this id.");
    await show();

    fireEvent.click(screen.getByRole("button", { name: SCANS_BUTTON }));
    await flush();

    expect(screen.getByRole("alert").textContent).toMatch(/No event with this id/);
    expect(pageText()).not.toMatch(/undefined/);
    expect(createObjectURL).not.toHaveBeenCalled();
  });
});

describe("the unrecognised-scans export", () => {
  it("hits the scans export route for this event, with no query string, and saves the named file", async () => {
    await show();

    fireEvent.click(screen.getByRole("button", { name: SCANS_BUTTON }));
    await flush();

    expect(scansExportRequests()).toHaveLength(1);
    expect(scansExportRequests()[0].search).toBe("");
    expect(exportRequests()).toHaveLength(0); // and it did not fire the attendance export
    expect(savedAs()).toBe(`EAMS-unrecognised-scans-2026-09-01-${EVENT_ID}.csv`);
  });
});
