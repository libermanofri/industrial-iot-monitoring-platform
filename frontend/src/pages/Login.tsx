import { useState, type FormEvent } from "react";
import { api, type CurrentUser } from "../api";
import { Button } from "../components/ui";

const input = "mt-1 w-full rounded-md border border-edge bg-panel-2 px-3 py-2 text-sm text-slate-100";

export function Login({ notice, onLogin }: { notice?: string; onLogin: (user: CurrentUser) => void }) {
  const [userName, setUserName] = useState("");
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(undefined);
    try {
      onLogin(await api.login(userName.trim(), password));
    } catch (err) {
      setError(err instanceof Error ? err.message : "Sign in failed");
      setPassword("");
      setBusy(false);
    }
  };

  return (
    <main className="flex min-h-full items-center justify-center p-5">
      <form onSubmit={submit} className="w-full max-w-sm space-y-4 rounded-lg border border-edge bg-panel p-6">
        <div className="flex items-center gap-3">
          <svg aria-hidden viewBox="0 0 32 32" className="h-9 w-9"><rect width="32" height="32" rx="6" fill="#0d1526" /><path d="M17 4 8 18h7l-1 10 9-14h-7z" fill="#34d399" /></svg>
          <div>
            <h1 className="font-semibold text-slate-100">Industrial Monitoring Platform</h1>
            <p className="text-xs text-slate-400">Sign in to view your sites</p>
          </div>
        </div>
        {(error ?? notice) && <p role="alert" className="rounded-md border border-red-500/40 bg-red-500/10 px-3 py-2 text-sm text-red-200">{error ?? notice}</p>}
        <label className="block text-sm text-slate-300">User name
          <input className={input} name="username" autoComplete="username" autoFocus required maxLength={64} value={userName} onChange={(e) => setUserName(e.target.value)} />
        </label>
        <label className="block text-sm text-slate-300">Password
          <input className={input} name="password" type="password" autoComplete="current-password" required maxLength={256} value={password} onChange={(e) => setPassword(e.target.value)} />
        </label>
        <Button type="submit" variant="primary" disabled={busy}>{busy ? "Signing in…" : "Sign in"}</Button>
        <p className="text-xs text-slate-500">Demo passwords are generated on first start: <code>./scripts/show-credentials.sh</code></p>
      </form>
    </main>
  );
}
