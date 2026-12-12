import { commandHeaders, readAllPages, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { api } from "@/session/session";

type Schemas = components["schemas"];
export type Dispute = Schemas["Dispute"];
export const MAX_FILES = 5;

export const loadOrderDisputes = async (orderId: string, signal: AbortSignal): Promise<Dispute[]> =>
  readApiResponse(await api.GET("/api/v1/orders/{id}/disputes", { params: { path: { id: orderId } }, signal })).data!;

export const loadDispute = async (id: string, signal: AbortSignal): Promise<Dispute> =>
  readApiResponse(await api.GET("/api/v1/disputes/{id}", { params: { path: { id } }, signal })).data!;

// The order's ETag proves that the participant has seen its current state.
export async function openDispute(orderId: string, reason: string, evidenceIds: string[], etag: string, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/orders/{id}/disputes", {
    params: { path: { id: orderId }, header: { ...commandHeaders(key), "If-Match": etag } }, body: { reason, evidenceIds },
  }));
}

export const loadDisputes = async (open: boolean, cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/disputes", { params: { query: { open, cursor, limit: 20 } }, signal })).data!;

export type LoadedCase = Schemas["DisputeCase"] & { order: Schemas["OrderView"]; history: Schemas["OrderHistoryEntry"][] };
export async function loadCase(id: string, signal: AbortSignal): Promise<LoadedCase> {
  const { data } = readApiResponse(await api.GET("/api/v1/admin/disputes/{id}", { params: { path: { id } }, signal }));
  const path = { id: data!.dispute.orderId };
  const [order, history] = await Promise.all([
    api.GET("/api/v1/orders/{id}", { params: { path }, signal }),
    readAllPages(async cursor =>
      readApiResponse(await api.GET("/api/v1/orders/{id}/history", { params: { path, query: { cursor, limit: 100 } }, signal })).data!),
  ]);
  return { ...data!, order: readApiResponse(order).data!, history };
}

export async function resolveDispute({ id, version }: Dispute, resolution: string, key: string): Promise<true> {
  readApiResponse(await api.POST("/api/v1/admin/disputes/{id}/resolve", {
    params: { path: { id }, header: { ...commandHeaders(key), "If-Match": `"${version}"` } }, body: { resolution },
  }));
  return true;
}
