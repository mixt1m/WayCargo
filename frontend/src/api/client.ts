import createClient from "openapi-fetch";
import type { components, paths } from "./generated/waycargo-v1";

type ProblemDetails = components["schemas"]["ProblemDetails"];
export type CursorPage<T> = { items: T[]; nextCursor: string | null };

export async function readAllPages<T>(page: (cursor?: string) => Promise<CursorPage<T>>): Promise<T[]> {
  const items: T[] = [];
  let cursor: string | undefined;
  do {
    const next = await page(cursor);
    items.push(...next.items);
    cursor = next.nextCursor ?? undefined;
  } while (cursor);
  return items;
}

export class HttpError extends Error {
  constructor(public readonly status: number, public readonly problem?: ProblemDetails, public readonly retryAfter?: string) {
    super(`Запрос завершился с кодом HTTP ${status}.`);
    this.name = "HttpError";
  }
}

export function createApiClient({ accessToken, transport }: {
  accessToken?: () => string | undefined;
  transport?: typeof fetch;
} = {}) {
  const client = createClient<paths>({ credentials: "same-origin", fetch: transport });
  if (accessToken) {
    client.use({
      onRequest({ request }) {
        const token = accessToken();
        if (token) request.headers.set("Authorization", `Bearer ${token}`);
      },
    });
  }
  return client;
}

export function readApiResponse<T>(result: { data?: T; error?: unknown; response: Response }) {
  const { response, data, error } = result;
  if (!response.ok) {
    const isProblem = response.headers.get("content-type")?.split(";")[0].trim().toLowerCase() === "application/problem+json";
    const problem = isProblem && error && typeof error === "object" && !Array.isArray(error) ? error as ProblemDetails : undefined;
    throw new HttpError(response.status, problem, response.headers.get("retry-after") ?? undefined);
  }

  return {
    data,
    etag: response.headers.get("etag"),
    accepted: response.status === 202,
    location: response.headers.get("location"),
    retryAfter: response.headers.get("retry-after"),
  };
}

export function createCommandKey(): string {
  return crypto.randomUUID();
}

export function commandHeaders(key: string, etag?: string) {
  return etag === undefined
    ? { "Idempotency-Key": key }
    : { "Idempotency-Key": key, "If-Match": etag };
}

export function readCsrfToken(cookie: string): string | undefined {
  const entry = cookie.split(";").map(value => value.trim()).find(value => value.startsWith("wc-csrf="));
  if (!entry) return undefined;
  try {
    return decodeURIComponent(entry.slice("wc-csrf=".length)) || undefined;
  } catch {
    return undefined;
  }
}
