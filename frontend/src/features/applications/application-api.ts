import { commandHeaders, readApiResponse, type CursorPage } from "@/api/client";
import { api } from "@/session/session";
import type { components } from "@/api/generated/waycargo-v1";
import { newestFirst, type Application } from "./application-model";

async function readAll(page: (cursor?: string) => Promise<CursorPage<Application>>): Promise<Application[]> {
  const items: Application[] = [];
  let cursor: string | undefined;
  do {
    const next = await page(cursor);
    items.push(...next.items);
    cursor = next.nextCursor ?? undefined;
  } while (cursor);
  return newestFirst(items);
}

export const loadMine = (signal: AbortSignal) => readAll(async cursor =>
  readApiResponse(await api.GET("/api/v1/transport-applications/mine", { params: { query: { cursor, limit: 100 } }, signal })).data!);

export const loadForCargo = (id: string, signal: AbortSignal) => readAll(async cursor =>
  readApiResponse(await api.GET("/api/v1/cargo/{id}/transport-applications", { params: { path: { id }, query: { cursor, limit: 100 } }, signal })).data!);

export async function submitApplication(recommendationId: string, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/transport-applications", { params: { header: commandHeaders(key) }, body: { recommendationId } }));
}

// Lists carry versions without ETags. The displayed version is sent, so a decision never applies to unseen changes.
const command = ({ id, version }: Application, key: string) =>
  ({ path: { id }, header: { ...commandHeaders(key), "If-Match": `"${version}"` } });

export async function approve(item: Application, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/transport-applications/{id}/approve", { params: command(item, key) }));
}

export async function reject(item: Application, reason: string, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/transport-applications/{id}/reject", { params: command(item, key), body: { reason } }));
}

export async function withdraw(item: Application, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/transport-applications/{id}/withdraw", { params: command(item, key) }));
}

export type DriverRating = Pick<components["schemas"]["ReviewPage"], "average" | "count">;
export const loadRating = async (driverId: string, signal: AbortSignal): Promise<DriverRating> =>
  readApiResponse(await api.GET("/api/v1/drivers/{id}/reviews", { params: { path: { id: driverId }, query: { limit: 1 } }, signal })).data!;
