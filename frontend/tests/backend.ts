import type { BrowserContext, Route } from "@playwright/test";

// The backend is replaced at the network boundary: these tests cover the browser side of the session contract.
export const profile = {
  id: "019b0000-0000-7000-8000-000000000001", version: "1", email: "anna@waycargo.test", displayName: "Анна Тестова",
  phone: null as string | null, roles: ["Shipper", "Driver"], emailConfirmed: true, mfaEnabled: false,
};

export function problem(route: Route, status: number, code: string, headers: Record<string, string> = {}) {
  return route.fulfill({ status, headers, contentType: "application/problem+json", body: JSON.stringify({ status, code }) });
}

export async function backend(context: BrowserContext, { signedIn = true, roles = profile.roles, unread = "0", disputes = () => [], handle }: {
  signedIn?: boolean; roles?: string[]; unread?: string; disputes?: () => unknown[]; handle?: (route: Route, call: string) => Promise<void> | undefined;
} = {}) {
  const calls: string[] = [];
  const state = { active: 0, overlapped: false, issued: 0, revoked: 0 };
  const cookie = () => context.addCookies([{ name: "wc-csrf", value: "csrf-value", domain: "127.0.0.1", path: "/" }]);
  if (signedIn) await cookie();
  const session = () => ({
    accessToken: `token-${++state.issued}`, accessTokenExpiresAt: new Date(Date.now() + 900_000).toISOString(),
    profile: { ...profile, roles },
  });
  await context.route("**/api/v1/**", async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname.replace("/api/v1", "");
    // The number in the menu is asked on every page, so only the tests about notifications see the request.
    if (path === "/notifications" && request.url().endsWith("limit=1")) return route.fulfill({ json: { items: [], nextCursor: null, unreadCount: unread } });
    if (request.method() === "GET" && /^\/orders\/[^/]+\/disputes$/.test(path)) return route.fulfill({ json: disputes() });
    calls.push(`${request.method()} ${path}`);
    if (path === "/auth/refresh") {
      state.overlapped ||= state.active++ > 0;
      await new Promise(resolve => setTimeout(resolve, 150));
      state.active--;
      return request.headers()["x-csrf-token"] === "csrf-value" ? route.fulfill({ json: session() }) : problem(route, 403, "Forbidden");
    }
    if (path === "/auth/login") {
      const { password, mfaCode } = request.postDataJSON() as { password: string; mfaCode: string | null };
      if (password !== "synthetic-pass-1") return problem(route, 401, "InvalidCredentials");
      if (roles.includes("Administrator") && !mfaCode) return problem(route, 401, "MfaRequired");
      await cookie();
      return route.fulfill({ json: session() });
    }
    if (path === "/users/me") {
      if (request.headers().authorization !== `Bearer token-${state.issued}` || state.issued <= state.revoked) return problem(route, 401, "Unauthorized");
      return route.fulfill({ json: { ...profile, roles }, headers: { ETag: '"1"' } });
    }
    // Pages whose data a test does not care about get empty lists.
    if (!handle && request.method() === "GET") {
      if (/^\/drivers\/[^/]+\/reviews$/.test(path)) {
        return route.fulfill({ json: { items: [], nextCursor: null, average: null, count: "0" } });
      }
      return route.fulfill({ json: { items: [], nextCursor: null, unreadCount: unread } });
    }
    return handle?.(route, `${request.method()} ${path}`) ?? route.fulfill({ status: 204 });
  });
  return { calls, state };
}
