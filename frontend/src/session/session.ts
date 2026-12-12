import { createApiClient, HttpError, readApiResponse, readCsrfToken } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";

export type AccountProfile = components["schemas"]["AccountProfile"];
type SessionResponse = components["schemas"]["SessionResponse"];

// "unavailable" means the server did not answer: the cookie may still be valid, so the user is not signed out.
export type SessionState =
  | { status: "loading" | "anonymous" | "unavailable"; profile?: undefined }
  | { status: "ready"; profile: AccountProfile };

type Access = { value: string; expiresAt: number };

const RENEW_BEFORE_MS = 30_000;
const initial: SessionState = { status: "loading" };
let state: SessionState = initial;
let access: Access | undefined;
let refreshing: Promise<void> | undefined;
let channel: BroadcastChannel | undefined;
const listeners = new Set<() => void>();

function publish(next: SessionState) {
  state = next;
  listeners.forEach(listener => listener());
}

function accept(session: SessionResponse) {
  access = { value: session.accessToken, expiresAt: Date.parse(session.accessTokenExpiresAt) };
  publish({ status: "ready", profile: session.profile });
}

function forget() {
  access = undefined;
  publish({ status: "anonymous" });
}

async function post(path: "refresh" | "logout" | "login", init: RequestInit): Promise<Response> {
  const response = await fetch(`/api/v1/auth/${path}`, { ...init, method: "POST", credentials: "same-origin", cache: "no-store" });
  if (!response.ok) {
    const isProblem = response.headers.get("content-type")?.startsWith("application/problem+json");
    readApiResponse({ response, error: isProblem ? await response.json() : undefined });
  }
  return response;
}

async function rotate() {
  // The cookie is read under the lock: another tab may have rotated the pair while this one waited.
  const csrf = readCsrfToken(document.cookie);
  if (!csrf) {
    forget();
    return;
  }

  try {
    const response = await post("refresh", { headers: { "X-CSRF-Token": csrf } });
    accept(await response.json() as SessionResponse);
  } catch (error) {
    if (error instanceof HttpError && (error.status === 401 || error.status === 403)) {
      forget();
    } else if (state.status !== "ready") {
      publish({ status: "unavailable" });
    }
  }
}

// Web Locks need a secure context, which session cookies require anyway.
async function exclusively(work: () => Promise<void>): Promise<void> {
  await (navigator.locks ? navigator.locks.request("wc-session", work) : work());
}

// Reusing a rotated refresh token revokes the whole family, so refreshes are serialized in the tab and across tabs.
export function refreshSession(): Promise<void> {
  refreshing ??= exclusively(rotate).finally(() => { refreshing = undefined; });
  return refreshing;
}

export function startSession() {
  if (!channel && typeof BroadcastChannel !== "undefined") {
    channel = new BroadcastChannel("wc-session");
    channel.onmessage = event => {
      if (event.data === "signed-in") void refreshSession();
      else forget();
    };
  }
  if (state.status === "loading") void refreshSession();
}

export function retrySession() {
  publish(initial);
  void refreshSession();
}

export async function signIn(email: string, password: string, mfaCode?: string) {
  const response = await post("login", {
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ email, password, mfaCode: mfaCode || null }),
  });
  accept(await response.json() as SessionResponse);
  channel?.postMessage("signed-in");
}

export async function signOut() {
  await refreshing;
  await exclusively(async () => {
    const csrf = readCsrfToken(document.cookie);
    if (csrf) await post("logout", { headers: { "X-CSRF-Token": csrf } });
  });
  forget();
  channel?.postMessage("signed-out");
}

export function updateProfile(profile: AccountProfile) {
  if (state.status === "ready") publish({ status: "ready", profile });
}

export const sessionStore = {
  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
  get: () => state,
  getServer: () => initial,
};

async function authorizedFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const request = new Request(input, init);
  if (!access || access.expiresAt - Date.now() < RENEW_BEFORE_MS) await refreshSession();
  const send = () => {
    const attempt = request.clone();
    if (access) attempt.headers.set("Authorization", `Bearer ${access.value}`);
    return fetch(attempt);
  };

  const used = access;
  const response = await send();
  if (response.status !== 401) return response;
  // Another request may already have renewed the token this one was sent with.
  if (access === used) await refreshSession();
  return access && access !== used ? send() : response;
}

export const api = createApiClient({ transport: authorizedFetch });
