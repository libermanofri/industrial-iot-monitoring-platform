// Run with `npm test`: Node's own test runner, no additional dependency.
import assert from "node:assert/strict";
import { test } from "node:test";
import { awaitConfirmation, CONFIRM_WITHIN_MS } from "../src/confirmation.ts";

const httpError = (status: number) => Object.assign(new Error(`HTTP ${status}`), { status });
/** Answers in order and repeats the last one. Counts requests and detects overlapping ones. */
function server(answers: (string | Error)[], latencyMs = 1) {
  const stats = { calls: 0, active: 0, overlapped: false };
  const fetchStatus = async () => {
    stats.overlapped ||= stats.active > 0;
    stats.active++;
    const answer = answers[Math.min(stats.calls++, answers.length - 1)];
    await new Promise((r) => setTimeout(r, latencyMs));
    stats.active--;
    if (answer instanceof Error) throw answer;
    return { status: answer };
  };
  return { stats, fetchStatus };
}
const never = () => new AbortController().signal;

test("the local deadline equals the confirmation window of the backend", () => assert.equal(CONFIRM_WITHIN_MS, 15_000));

for (const state of ["Applied", "Rejected"])
  test(`${state} is reported as soon as the site answers`, async () => {
    const s = server(["Submitted", "Submitted", state]);
    assert.deepEqual(await awaitConfirmation(s.fetchStatus, never(), 1000, 5), { state });
    assert.equal(s.stats.calls, 3);
  });

test("a command unknown to the server ends immediately", async () => {
  const s = server(["Submitted", httpError(404)]);
  assert.deepEqual(await awaitConfirmation(s.fetchStatus, never(), 1000, 5), { state: "Unconfirmed", cause: "forgotten" });
  assert.equal(s.stats.calls, 2);
});

test("a restarting server is asked again until it answers", async () => {
  const s = server([httpError(502), new TypeError("Failed to fetch"), "Applied"]);
  assert.deepEqual(await awaitConfirmation(s.fetchStatus, never(), 1000, 5), { state: "Applied" });
});

for (const [name, answer] of [["endless Submitted", "Submitted"], ["endless errors", httpError(503)]] as const)
  test(`${name} ends at the deadline`, async () => {
    const s = server([answer]);
    assert.deepEqual(await awaitConfirmation(s.fetchStatus, never(), 60, 5), { state: "Unconfirmed", cause: "timeout" });
    const calls = s.stats.calls;
    await new Promise((r) => setTimeout(r, 40));
    assert.equal(s.stats.calls, calls); // polling has really stopped
  });

test("a hanging request is aborted at the deadline", async () => {
  let aborted = false;
  const hang = (signal: AbortSignal) => new Promise<never>((_, reject) => signal.addEventListener("abort", () => { aborted = true; reject(signal.reason); }));
  // keeps the process alive: the timer of AbortSignal.timeout() does not
  const alive = setTimeout(() => {}, 2000);
  assert.deepEqual(await awaitConfirmation(hang, never(), 50, 5), { state: "Unconfirmed", cause: "timeout" });
  clearTimeout(alive);
  assert.ok(aborted);
});

test("slow answers never overlap", async () => {
  const s = server(["Submitted", "Submitted", "Applied"], 20);
  await awaitConfirmation(s.fetchStatus, never(), 1000, 1);
  assert.equal(s.stats.overlapped, false);
});

test("leaving the page stops polling without an outcome", async () => {
  const s = server(["Submitted"]);
  const page = new AbortController();
  setTimeout(() => page.abort(), 25);
  assert.equal(await awaitConfirmation(s.fetchStatus, page.signal, 1000, 5), undefined);
});
