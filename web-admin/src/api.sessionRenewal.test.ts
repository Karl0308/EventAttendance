/** @vitest-environment happy-dom */

// D-107 — the session renewal a page load starts: the cross-tab Web Lock and the bounded startup retry.
//
// A "tab" here is a fresh copy of `api.ts` + `authSession.ts` (`vi.resetModules()` then import): module
// state is exactly what a tab owns, so two copies sharing one stubbed `navigator.locks` and one stubbed
// `fetch` is two tabs sharing one cookie jar.

import { afterEach, describe, expect, it, vi } from "vitest";

import type * as ApiModule from "./api";
import type * as AuthSessionModule from "./authSession";

const RENEWAL_LOCK_NAME = "eams-session-renewal";
// `REQUEST_TIMEOUT_MS` in api.ts is private; this is the budget the test expects it to be.
const ATTEMPT_TIMEOUT_MS = 15_000;

const ISSUED = {
  tokenType: "Bearer",
  accessToken: "access-token",
  expiresAt: "2026-01-01T00:00:00Z",
  user: {
    id: "11111111-1111-1111-1111-111111111111",
    schoolId: "22222222-2222-2222-2222-222222222222",
    email: "registrar@usa.edu.ph",
    fullName: "Reg Istrar",
    permissions: [],
  },
};

const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

interface Tab {
  readonly api: typeof ApiModule.api;
  readonly retryDelaysMs: readonly number[];
  readonly session: typeof AuthSessionModule;
}

async function freshTab(): Promise<Tab> {
  vi.resetModules();
  const session = await import("./authSession");
  const apiModule = await import("./api");
  return { api: apiModule.api, retryDelaysMs: apiModule.RESTORE_RETRY_DELAYS_MS, session };
}

/** An in-process Web Locks stand-in: exclusive requests for one name run strictly one after another. */
function stubLocks(): { readonly requested: string[] } {
  const requested: string[] = [];
  let tail: Promise<unknown> = Promise.resolve();
  const request = <T>(name: string, _options: unknown, callback: (lock: null) => Promise<T>): Promise<T> => {
    requested.push(name);
    const run = tail.then(() => callback(null));
    tail = run.then(
      () => undefined,
      () => undefined,
    );
    return run;
  };
  vi.stubGlobal("navigator", { locks: { request } });
  return { requested };
}

const stubNoLocks = (): void => {
  vi.stubGlobal("navigator", {});
};

interface PendingCall {
  readonly resolve: (response: Response) => void;
  readonly reject: (reason: unknown) => void;
}

/** A `fetch` whose every call stays open until the test settles it, honouring the abort signal. */
function stubHangingFetch(): PendingCall[] {
  const calls: PendingCall[] = [];
  vi.stubGlobal(
    "fetch",
    (_input: RequestInfo | URL, init?: RequestInit) =>
      new Promise<Response>((resolve, reject) => {
        calls.push({ resolve, reject });
        init?.signal?.addEventListener("abort", () => {
          reject(init.signal?.reason);
        });
      }),
  );
  return calls;
}

/** A `fetch` that answers from a script, one entry per call; the last entry repeats. */
function stubScriptedFetch(script: readonly (() => Promise<Response>)[]): { count: () => number } {
  let calls = 0;
  vi.stubGlobal("fetch", () => {
    const step = script[Math.min(calls, script.length - 1)];
    calls += 1;
    return step();
  });
  return { count: () => calls };
}

const refuseConnection = (): Promise<Response> => Promise.reject(new TypeError("Failed to fetch"));

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.resetModules();
});

describe("renewSession cross-tab lock", () => {
  it("serializes two tabs' renewals: the second refresh starts only after the first settles", async () => {
    const locks = stubLocks();
    const calls = stubHangingFetch();
    const tabA = await freshTab();
    const tabB = await freshTab();

    const a = tabA.api.restoreSession();
    const b = tabB.api.restoreSession();

    await vi.waitFor(() => expect(calls).toHaveLength(1));
    // Give tab B every chance to jump the queue; it must still be waiting on the lock.
    await new Promise((resolve) => setTimeout(resolve, 25));
    expect(calls).toHaveLength(1);

    calls[0].resolve(json(200, ISSUED));
    await a;

    await vi.waitFor(() => expect(calls).toHaveLength(2));
    calls[1].resolve(json(200, ISSUED));
    await b;

    expect(locks.requested).toEqual([RENEWAL_LOCK_NAME, RENEWAL_LOCK_NAME]);
    expect(tabA.session.sessionState().status).toBe("signedIn");
    expect(tabB.session.sessionState().status).toBe("signedIn");
  });

  it("keeps the in-tab single flight: concurrent callers in one tab take the lock and call refresh once", async () => {
    const locks = stubLocks();
    const fetcher = stubScriptedFetch([() => Promise.resolve(json(200, ISSUED))]);
    const tab = await freshTab();

    await Promise.all([tab.api.restoreSession(), tab.api.restoreSession()]);

    expect(fetcher.count()).toBe(1);
    expect(locks.requested).toEqual([RENEWAL_LOCK_NAME]);
  });

  it("falls back to the per-tab guard when navigator.locks is missing", async () => {
    stubNoLocks();
    const fetcher = stubScriptedFetch([() => Promise.resolve(json(200, ISSUED))]);
    const tab = await freshTab();

    await Promise.all([tab.api.restoreSession(), tab.api.restoreSession()]);

    expect(fetcher.count()).toBe(1);
    expect(tab.session.sessionState().status).toBe("signedIn");
  });

  it("treats a null navigator.locks as unsupported: per-tab fallback, no refusal warning", async () => {
    vi.stubGlobal("navigator", { locks: null });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const fetcher = stubScriptedFetch([() => Promise.resolve(json(200, ISSUED))]);
    const tab = await freshTab();

    await Promise.all([tab.api.restoreSession(), tab.api.restoreSession()]);

    expect(fetcher.count()).toBe(1);
    expect(tab.session.sessionState().status).toBe("signedIn");
    expect(warn).not.toHaveBeenCalled();
  });

  it("renews without the lock, and says so, when the lock manager refuses", async () => {
    const request = (): Promise<never> => Promise.reject(new DOMException("denied", "SecurityError"));
    vi.stubGlobal("navigator", { locks: { request } });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    const fetcher = stubScriptedFetch([() => Promise.resolve(json(200, ISSUED))]);
    const tab = await freshTab();

    await tab.api.restoreSession();

    expect(fetcher.count()).toBe(1);
    expect(tab.session.sessionState().status).toBe("signedIn");
    expect(warn).toHaveBeenCalled();
  });

  it("does not re-present the cookie outside the lock when the callback itself rejects", async () => {
    stubLocks();
    const error = vi.spyOn(console, "error").mockImplementation(() => undefined);
    // Call 1 is the read answered 401; call 2 is the refresh; any further call is a second present.
    const fetcher = stubScriptedFetch([
      () => Promise.resolve(json(401, {})),
      () => Promise.resolve(json(200, ISSUED)),
    ]);
    const tab = await freshTab();
    tab.session.beginSession("stale-token", ISSUED.user);
    // A session listener throwing makes `runRenewal` reject after the refresh call has been made.
    tab.session.subscribeToSession(() => {
      throw new Error("listener blew up");
    });

    // The read still fails (the renewal did not land), but as an answer, not as a crash.
    await expect(tab.api.listEvents()).rejects.toThrow();

    expect(fetcher.count()).toBe(2);
    expect(error).toHaveBeenCalled();
  });
});

describe("restoreSession startup retry", () => {
  it("retries an unreachable API on RESTORE_RETRY_DELAYS_MS, then signs out as 'never'", async () => {
    vi.useFakeTimers();
    vi.spyOn(console, "debug").mockImplementation(() => undefined);
    stubNoLocks();
    const fetcher = stubScriptedFetch([refuseConnection]);
    const tab = await freshTab();

    const done = tab.api.restoreSession();
    await vi.advanceTimersByTimeAsync(0);
    expect(fetcher.count()).toBe(1);

    let attempts = 1;
    for (const wait of tab.retryDelaysMs) {
      await vi.advanceTimersByTimeAsync(wait - 1);
      expect(fetcher.count()).toBe(attempts); // not before the delay has elapsed
      await vi.advanceTimersByTimeAsync(1);
      attempts += 1;
      expect(fetcher.count()).toBe(attempts);
    }

    await done;
    expect(fetcher.count()).toBe(tab.retryDelaysMs.length + 1);
    expect(tab.session.sessionState()).toEqual({ status: "anonymous", endedBecause: "never" });
  });

  it("keeps the session when a retry gets through (503, 502, then 200)", async () => {
    vi.useFakeTimers();
    vi.spyOn(console, "debug").mockImplementation(() => undefined);
    stubNoLocks();
    const fetcher = stubScriptedFetch([
      () => Promise.resolve(json(503, {})),
      () => Promise.resolve(json(502, {})),
      () => Promise.resolve(json(200, ISSUED)),
    ]);
    const tab = await freshTab();

    const done = tab.api.restoreSession();
    await vi.runAllTimersAsync();
    await done;

    expect(fetcher.count()).toBe(3);
    expect(tab.session.sessionState().status).toBe("signedIn");
  });

  it.each([401, 403])("never retries a definitive %i: signs out as 'expired' with no wait", async (status) => {
    vi.useFakeTimers();
    stubNoLocks();
    const fetcher = stubScriptedFetch([() => Promise.resolve(json(status, {}))]);
    const tab = await freshTab();

    // No timer is advanced: a retry would sit on `delay` forever and this would never resolve.
    await tab.api.restoreSession();

    expect(fetcher.count()).toBe(1);
    expect(tab.session.sessionState()).toEqual({ status: "anonymous", endedBecause: "expired" });
  });

  it("bounds a hung API: every attempt is aborted at its timeout, so the total wall time is finite", async () => {
    vi.useFakeTimers();
    vi.spyOn(console, "debug").mockImplementation(() => undefined);
    // `AbortSignal.timeout` runs on the platform's clock, which fake timers do not reach; rebuild it on the
    // faked `setTimeout` so the budget the code asks for is the budget the test spends.
    const budgets: number[] = [];
    vi.spyOn(AbortSignal, "timeout").mockImplementation((ms: number) => {
      budgets.push(ms);
      const controller = new AbortController();
      setTimeout(() => {
        controller.abort(new DOMException("The operation timed out.", "TimeoutError"));
      }, ms);
      return controller.signal;
    });
    stubNoLocks();
    const calls = stubHangingFetch();
    const tab = await freshTab();

    const done = tab.api.restoreSession();
    await vi.advanceTimersByTimeAsync(ATTEMPT_TIMEOUT_MS - 1);
    expect(calls).toHaveLength(1);

    // The first attempt times out, then the first retry delay elapses, then attempt two starts.
    await vi.advanceTimersByTimeAsync(1 + tab.retryDelaysMs[0]);
    expect(calls).toHaveLength(2);

    await vi.runAllTimersAsync();
    await done;

    expect(calls).toHaveLength(tab.retryDelaysMs.length + 1);
    expect(budgets.every((ms) => ms === ATTEMPT_TIMEOUT_MS)).toBe(true);
    expect(tab.session.sessionState()).toEqual({ status: "anonymous", endedBecause: "never" });
  });
});
