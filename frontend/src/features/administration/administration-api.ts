import { commandHeaders, readAllPages, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { loadOrderDisputes, type Dispute } from "@/features/disputes/dispute-api";
import type { HistoryEntry } from "@/features/orders/order-model";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { api } from "@/session/session";

type Schemas = components["schemas"];
export type User = Schemas["AdminUser"];
export type Review = Schemas["AdminReview"];
export type AuditEntry = Schemas["AdministrativeAudit"];

const page = (cursor: string | undefined) => ({ query: { cursor, limit: 20 } });
// The displayed version is sent, so a decision never applies to something the administrator has not seen.
const decision = (id: string, version: string, key: string) => ({ path: { id }, header: { ...commandHeaders(key), "If-Match": `"${version}"` } });

export const adminTime = (isoUtc: string) => `${formatDateTime(isoUtc, defaultTimeZone)} МСК`;

export const loadUsers = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/users", { params: page(cursor), signal })).data!;

export const suspendUser = async ({ account }: User, reason: string, key: string) =>
  readApiResponse(await api.POST("/api/v1/admin/users/{id}/suspend", { params: decision(account.id, account.version, key), body: { reason } }));

export const loadAdminOrders = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/orders", { params: page(cursor), signal })).data!;

export type LoadedAdminOrder = Schemas["AdminOrderView"] & { history: HistoryEntry[]; disputes: Dispute[] };
export async function loadAdminOrder(id: string, signal: AbortSignal): Promise<LoadedAdminOrder> {
  const path = { id };
  const [order, history, disputes] = await Promise.all([
    api.GET("/api/v1/admin/orders/{id}", { params: { path }, signal }),
    readAllPages(async cursor =>
      readApiResponse(await api.GET("/api/v1/orders/{id}/history", { params: { path, query: { cursor, limit: 100 } }, signal })).data!),
    loadOrderDisputes(id, signal),
  ]);
  return { ...readApiResponse(order).data!, history, disputes };
}

export const loadAdminReviews = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/reviews", { params: page(cursor), signal })).data!;

export const moderateReview = async ({ id, version, hidden }: Review, reason: string, key: string) =>
  readApiResponse(await api.POST("/api/v1/admin/reviews/{id}/moderate", { params: decision(id, version, key), body: { hidden: !hidden, reason } }));

export const loadAudit = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/audit", { params: page(cursor), signal })).data!;
