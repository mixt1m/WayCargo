import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import type { CargoDetails } from "@/features/cargo/cargo-model";
import type { Trip } from "@/features/trips/trip-model";
import { formatDateTime } from "@/lib/format";
import type { Point } from "@/lib/place";
import { defaultTimeZone } from "@/lib/time-zones";

type Schemas = components["schemas"];
export type Order = Schemas["OrderView"];
type OrderState = Schemas["OrderState"];
export type HistoryEntry = Schemas["OrderHistoryEntry"];
export type Side = "carrier" | "shipper";

export const orderStates: Record<OrderState, { label: string; tone: Tone }> = {
  Confirmed: { label: "Ждёт погрузки", tone: "accent" },
  Loaded: { label: "Погружен", tone: "warning" },
  InTransit: { label: "В пути", tone: "warning" },
  Delivered: { label: "Доставлен", tone: "success" },
  Closed: { label: "Завершён", tone: "neutral" },
  Cancelled: { label: "Отменён", tone: "danger" },
};
export const orderTitle = ({ cargoTitle, order }: Order) => cargoTitle ?? `Заказ от ${formatDateTime(order.confirmedAt, defaultTimeZone)} МСК`;
export const isOpen = ({ order }: Order) => order.state !== "Closed" && order.state !== "Cancelled";

const stages: OrderState[] = ["Confirmed", "Loaded", "InTransit", "Delivered", "Closed"];
const stageNames: Record<OrderState, string> = {
  Confirmed: "Перевозчик выбран", Loaded: "Груз погружен", InTransit: "Груз в пути", Delivered: "Груз доставлен",
  Closed: "Отправитель принял груз", Cancelled: "Заказ отменён",
};

// Everything that happened, then the stages still ahead.
export function orderSteps(history: readonly HistoryEntry[]): { label: string; at?: string; note?: string }[] {
  const past = history.map(({ state, reason, occurredAt }) => ({
    at: occurredAt,
    label: reason === "DisputeOpened" ? "Открыт спор" : reason === "DisputeResolved" ? "Спор решён"
      : reason === "AutoClosed" ? "Заказ закрыт автоматически" : stageNames[state],
    note: state === "Cancelled" ? reason ?? undefined : undefined,
  }));
  const last = history.at(-1)?.state;
  const ahead = last && last !== "Cancelled" ? stages.slice(stages.indexOf(last) + 1) : [];
  return [...past, ...ahead.map(state => ({ label: stageNames[state] }))];
}

type LoadStop = { address: string; point: Point; zone: string; window: { start: string; end: string } };
export type OrderLoad = { pickup: LoadStop; delivery: LoadStop; pieceCount: number; totalMassKg: string; totalVolumeM3: string };

const loadStop = ({ place, window }: Pick<Schemas["Visit"], "place" | "window">): LoadStop =>
  ({ address: place.displayAddress, point: place.location, zone: place.timeZoneId, window });

export const fromCargo = (cargo: CargoDetails): OrderLoad =>
  ({ ...cargo, pickup: loadStop(cargo.pickup), delivery: loadStop(cargo.delivery) });

// The API hides the cargo from its carrier after the publication, so the load and addresses come from the trip.
export function fromTrip(trip: Trip, orderId: string): OrderLoad | undefined {
  const cargo = trip.commitments.find(item => item.orderId === orderId)?.cargo;
  if (!cargo) return undefined;
  return { ...cargo, pickup: loadStop(cargo.pickup), delivery: loadStop(cargo.delivery), pieceCount: cargo.pieces.length };
}

// Pickup and delivery are marked strictly in the order of the trip.
export function orderStop(trip: Trip, orderId: string, kind: "Pickup" | "Delivery"): { id: string; reachable: boolean } | undefined {
  const stops = trip.plan?.stops.map(({ stop }) => stop) ?? [];
  const stop = stops.find(item => item.orderId === orderId && item.kind === kind);
  return stop && { id: stop.id, reachable: trip.state === "Active" && stops.find(item => item.state !== "Completed") === stop };
}
