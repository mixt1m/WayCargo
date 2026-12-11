import { expect, test } from "@playwright/test";
import { commandHeaders, createApiClient, HttpError, readApiResponse, readCsrfToken } from "../src/api/client";
import { formatDateTime, formatRubles } from "../src/lib/format";

test("preserves exact wire values and opaque headers", () => {
  expect(formatRubles({ amount: "9007199254740993123.45", currency: "RUB" })).toBe("9 007 199 254 740 993 123,45 ₽");
  expect(formatDateTime("2026-12-11T08:30:00Z", "Europe/Moscow")).toContain("11:30");
  expect(commandHeaders("retry-key", '"10"')).toEqual({ "Idempotency-Key": "retry-key", "If-Match": '"10"' });
  expect(readCsrfToken("wc-csrf-old=ignored; wc-csrf=test%2Bvalue")).toBe("test+value");
  expect(readCsrfToken("wc-csrf=%broken")).toBeUndefined();
  expect(readApiResponse({
    response: new Response(null, { status: 202, headers: { Location: "/job/1", ETag: '"9007199254740993123"' } }),
  })).toMatchObject({ accepted: true, location: "/job/1", etag: '"9007199254740993123"' });
});

test("maps Problem Details and retains retry metadata", () => {
  const consume = () => readApiResponse({
    error: { code: "version_mismatch", traceId: "test-id" },
    response: new Response(null, { status: 412, headers: { "Content-Type": "application/problem+json", "Retry-After": "3" } }),
  });
  expect(consume).toThrow(HttpError);
  expect(consume).toThrow(expect.objectContaining({
    status: 412, retryAfter: "3", problem: { code: "version_mismatch", traceId: "test-id" },
  }));
});

test("client preserves cancellation and reads the access token on request", async () => {
  const controller = new AbortController();
  const client = createApiClient({
    accessToken: () => "synthetic-token",
    transport: async request => {
      expect(request).toBeInstanceOf(Request);
      const built = request as Request;
      expect(built.credentials).toBe("same-origin");
      expect(built.headers.get("authorization")).toBe("Bearer synthetic-token");
      controller.abort();
      built.signal.throwIfAborted();
      throw new Error("Expected cancellation");
    },
  });
  await expect(client.GET("/api/v1/users/me", {
    baseUrl: "https://example.test", signal: controller.signal,
  })).rejects.toMatchObject({ name: "AbortError" });
});
