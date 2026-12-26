/** How long the site has to confirm a command; the backend applies the same limit. */
export const CONFIRM_WITHIN_MS = 15_000;
const POLL_EVERY_MS = 700;

export type Confirmation = "Applied" | "Rejected" | "Unconfirmed";
/** `forgotten`: the server does not know the command, for example because it restarted. `timeout`: nobody answered. */
export interface Outcome { state: Confirmation; cause?: "timeout" | "forgotten" }

/**
 * Asks for the status of one command until it is final. Always ends: with the answer of the site, when the
 * server does not know the command, or at the local deadline (also when requests fail or hang).
 * One request at a time. Never sends the command again. Returns undefined when `signal` aborts first.
 */
export async function awaitConfirmation(
  fetchStatus: (signal: AbortSignal) => Promise<{ status: string }>, signal: AbortSignal, withinMs = CONFIRM_WITHIN_MS, everyMs = POLL_EVERY_MS,
): Promise<Outcome | undefined> {
  const deadline = AbortSignal.timeout(withinMs);
  const stop = AbortSignal.any([signal, deadline]);
  while (!stop.aborted) {
    try {
      const { status } = await fetchStatus(stop);
      if (signal.aborted) return undefined;
      if (status === "Applied" || status === "Rejected") return { state: status };
      if (status === "Unconfirmed") return { state: status, cause: "timeout" };
    } catch (e) {
      if (signal.aborted) return undefined;
      if ((e as { status?: number }).status === 404) return { state: "Unconfirmed", cause: "forgotten" };
      // anything else (server restarting, network) may pass before the deadline
    }
    await new Promise<void>((resolve) => {
      if (stop.aborted) return resolve();
      const done = () => { clearTimeout(timer); stop.removeEventListener("abort", done); resolve(); };
      const timer = setTimeout(done, everyMs);
      stop.addEventListener("abort", done);
    });
  }
  return signal.aborted ? undefined : { state: "Unconfirmed", cause: "timeout" };
}
