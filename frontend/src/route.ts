import { useEffect, useState } from "react";

export const sitePages = [
  { id: "overview", label: "Overview" },
  { id: "devices", label: "Devices" },
  { id: "alerts", label: "Alerts & Incidents" },
  { id: "telemetry", label: "Telemetry Health" },
  { id: "simulation", label: "Simulation Control" },
] as const;
export type SitePage = (typeof sitePages)[number]["id"];

export type Route = { view: "fleet" } | { view: "audit" } | { view: "site"; siteId: string; page: SitePage };

export const siteHref = (siteId: string, page: SitePage = "overview") => `#/sites/${siteId}/${page}`;

/** The selected site is part of the URL: reloads and bookmarks keep it, and there is no second copy to get out of step. */
export function parseRoute(hash: string): Route {
  const [first, siteId, page] = hash.replace(/^#\//, "").split("/");
  if (first === "audit") return { view: "audit" };
  if (first === "sites" && siteId) return { view: "site", siteId, page: sitePages.find((p) => p.id === page)?.id ?? "overview" };
  return { view: "fleet" };
}

export function useRoute(): Route {
  const [route, setRoute] = useState(() => parseRoute(window.location.hash));
  useEffect(() => {
    const onHash = () => setRoute(parseRoute(window.location.hash));
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);
  return route;
}
