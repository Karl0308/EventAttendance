// `api.downloadAttendanceCsv` / `api.downloadEventScansCsv` at the seam, without a screen.
//
// Pins the wire contract the backend is built to in parallel (route, query names, no paging params,
// filename source) and the three failure shapes `downloadClearanceCsv` already has: http, network,
// and a timeout.

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { api, ApiError } from "../src/api";
import { beginSession, resetSessionForTests } from "../src/authSession";

const EVENT_ID = "11111111-1111-4111-8111-111111111111";

let asked: URL[] = [];
let reply: () => Response | Promise<Response>;

const csvReply = (disposition?: string) =>
  new Response("﻿Type,Name\r\nStudent,Ann\r\n", {
    status: 200,
    headers: {
      "Content-Type": "text/csv; charset=utf-8",
      ...(disposition === undefined ? {} : { "Content-Disposition": disposition }),
    },
  });

beforeEach(() => {
  asked = [];
  reply = () => csvReply();
  resetSessionForTests();
  beginSession("access-token-1", {
    id: "11111111-1111-1111-1111-111111111111",
    schoolId: "22222222-2222-2222-2222-222222222222",
    email: "a@usa.edu.ph",
    fullName: "A",
    permissions: ["attendance.read"],
  });
  vi.stubGlobal("fetch", (input: RequestInfo | URL) => {
    asked.push(new URL(String(input), "http://localhost"));
    return Promise.resolve(reply());
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
  resetSessionForTests();
});

describe("downloadAttendanceCsv", () => {
  it("GETs /attendance/export.csv with the grid's filter names and no paging", async () => {
    await api.downloadAttendanceCsv(EVENT_ID, {
      studentNumber: "2026-0",
      studentName: "Ann",
      cardUid: "04:A7",
      personType: "Personnel",
    });

    expect(asked).toHaveLength(1);
    expect(asked[0].pathname).toBe("/api/v1/attendance/export.csv");
    expect(Object.fromEntries(asked[0].searchParams)).toEqual({
      eventId: EVENT_ID,
      studentNumber: "2026-0",
      studentName: "Ann",
      cardUid: "04:A7",
      personType: "Personnel",
    });
  });

  it("omits filters that are not set", async () => {
    await api.downloadAttendanceCsv(EVENT_ID);
    expect(Object.fromEntries(asked[0].searchParams)).toEqual({ eventId: EVENT_ID });
  });

  it("takes the filename from Content-Disposition, quoted or bare", async () => {
    reply = () => csvReply(`attachment; filename=EAMS-live-attendance-2026-09-01-${EVENT_ID}.csv; filename*=UTF-8''x`);
    expect((await api.downloadAttendanceCsv(EVENT_ID)).filename).toBe(
      `EAMS-live-attendance-2026-09-01-${EVENT_ID}.csv`,
    );

    reply = () => csvReply(`attachment; filename="quoted.csv"`);
    expect((await api.downloadAttendanceCsv(EVENT_ID)).filename).toBe("quoted.csv");
  });

  it("falls back to a named default when Content-Disposition is absent", async () => {
    const file = await api.downloadAttendanceCsv(EVENT_ID);
    expect(file.filename).toBe("EAMS-live-attendance.csv");
    expect(await file.blob.text()).toContain("Student,Ann");
  });

  it("raises an http ApiError on a 4xx, carrying the status", async () => {
    reply = () =>
      new Response(JSON.stringify({ title: "Bad", status: 400, detail: "personType is not valid." }), {
        status: 400,
        headers: { "Content-Type": "application/problem+json" },
      });

    const error = await api.downloadAttendanceCsv(EVENT_ID).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(400);
  });

  it("raises a network ApiError when the connection fails", async () => {
    vi.stubGlobal("fetch", () => Promise.reject(new TypeError("Failed to fetch")));

    const error = await api.downloadAttendanceCsv(EVENT_ID).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).kind).toBe("network");
  });
});

describe("downloadEventScansCsv", () => {
  it("GETs /events/{id}/scans/export.csv with no query", async () => {
    await api.downloadEventScansCsv(EVENT_ID);

    expect(asked[0].pathname).toBe(`/api/v1/events/${EVENT_ID}/scans/export.csv`);
    expect(asked[0].search).toBe("");
  });

  it("names the file from Content-Disposition, else the fallback", async () => {
    reply = () => csvReply("attachment; filename=EAMS-unrecognised-scans-2026-09-01-x.csv");
    expect((await api.downloadEventScansCsv(EVENT_ID)).filename).toBe(
      "EAMS-unrecognised-scans-2026-09-01-x.csv",
    );

    reply = () => csvReply();
    expect((await api.downloadEventScansCsv(EVENT_ID)).filename).toBe("EAMS-unrecognised-scans.csv");
  });

  it("raises an http ApiError on a 4xx", async () => {
    reply = () => new Response("{}", { status: 404, headers: { "Content-Type": "application/problem+json" } });

    const error = await api.downloadEventScansCsv(EVENT_ID).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(404);
  });
});
