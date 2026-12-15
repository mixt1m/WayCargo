import { commandHeaders, HttpError, readAllPages, readApiResponse } from "@/api/client";
import { loadCargo } from "@/features/cargo/cargo-api";
import { loadTrip } from "@/features/trips/trip-api";
import type { Trip } from "@/features/trips/trip-model";
import { api, sessionStore } from "@/session/session";
import { fromCargo, fromTrip, type HistoryEntry, type Order, type OrderLoad, type Side } from "./order-model";

// One account may be a carrier in some orders and a shipper in others, and the API returns them together.
const isMine = ({ order }: Order, side: Side) =>
  (side === "carrier" ? order.driverId : order.shipperId) === sessionStore.get().profile?.id;

export const loadOrders = async (side: Side, signal: AbortSignal): Promise<Order[]> =>
  (await readAllPages(async cursor =>
    readApiResponse(await api.GET("/api/v1/orders/mine", { params: { query: { cursor, limit: 100 } }, signal })).data!))
    .filter(item => isMine(item, side)).reverse();

// The trip comes only to the carrier, who needs its stops to move the order.
export async function loadLoad({ order }: Order, side: Side, signal?: AbortSignal): Promise<{ load?: OrderLoad; trip?: Trip }> {
  if (side === "shipper") return { load: fromCargo((await loadCargo(order.cargoId, signal)).cargo) };
  const { trip } = await loadTrip(order.tripId, signal);
  return { trip, load: fromTrip(trip, order.id) };
}

// The links of notifications do not know whether the reader carries or sends the cargo.
export class OtherSideError extends Error {
  constructor(public readonly side: Side) { super("Заказ относится к другому кабинету."); }
}

export type LoadedOrder = { view: Order; etag: string; history: HistoryEntry[]; load?: OrderLoad; trip?: Trip };

export async function loadOrderView(id: string, side: Side, signal?: AbortSignal) {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/orders/{id}", { params: { path: { id } }, signal }));
  const other = side === "carrier" ? "shipper" : "carrier";
  if (!isMine(data!, side) && isMine(data!, other)) throw new OtherSideError(other);
  if (!isMine(data!, side)) throw new HttpError(404, { code: "NotFound" } as HttpError["problem"]);
  return { view: data!, etag: etag! };
}

export async function loadOrder(id: string, side: Side, signal?: AbortSignal): Promise<LoadedOrder> {
  const { view, etag } = await loadOrderView(id, side, signal);
  const [history, load] = await Promise.all([
    readAllPages(async cursor =>
      readApiResponse(await api.GET("/api/v1/orders/{id}/history", { params: { path: { id }, query: { cursor, limit: 100 } }, signal })).data!),
    loadLoad(view, side, signal),
  ]);
  return { view, etag, history, ...load };
}

export type OrderCommand = { action: "loaded"; stopId: string } | { action: "in-transit" | "close" }
  | { action: "delivered"; stopId: string; evidenceId: string } | { action: "cancel"; reason: string };

export async function moveOrder(id: string, command: OrderCommand, etag: string, key: string): Promise<void> {
  const params = { path: { id }, header: { ...commandHeaders(key), "If-Match": etag } };
  switch (command.action) {
    case "loaded":
      readApiResponse(await api.POST("/api/v1/orders/{id}/loaded", { params, body: { stopId: command.stopId } }));
      break;
    case "delivered":
      readApiResponse(await api.POST("/api/v1/orders/{id}/delivered", { params, body: { stopId: command.stopId, evidenceId: command.evidenceId } }));
      break;
    case "cancel":
      readApiResponse(await api.POST("/api/v1/orders/{id}/cancel", { params, body: { reason: command.reason } }));
      break;
    default:
      readApiResponse(await api.POST(`/api/v1/orders/{id}/${command.action}`, { params }));
  }
}
