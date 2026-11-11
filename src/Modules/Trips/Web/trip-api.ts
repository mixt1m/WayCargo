import type { Point } from "../../Routing/Web/routing-api";
import { createMatchingApi } from "../../Matching/Web/matching-api";

export type TripState = "Draft" | "Planned" | "Active" | "Completed" | "Cancelled";
export type StopKind = "Start" | "Waypoint" | "Break" | "End" | "Pickup" | "Delivery";
export type Window = { start: string; end: string };
export type Place = { location: Point; displayAddress: string; timeZoneId: string };
export type Visit = { place: Place; window: Window; serviceSeconds: string };
export type StopInput = { id: string | null; kind: StopKind; visit: Visit };
export type OperationalBase = { location: Point; at: string };
export type CostProfile = Record<"litersPer100Km" | "rubPerLiter" | "operatingRubPerKm" |
  "drivingRubPerHour" | "serviceWaitRubPerHour", string | null>;
export type TripInput = {
  vehicleId: string; departure: string; latestEnd: string; stops: StopInput[]; unavailable: Window[];
  maxExtraMeters?: string; maxExtraSeconds?: string; frozenHorizonSeconds?: string; costs?: CostProfile | null;
};
export type Trip = {
  id: string; version: string; state: TripState; input: TripInput; vehicleId: string;
  commitments: unknown[]; base: OperationalBase | null;
  plan: {
    version: string;
    stops: { arrival: string; departure: string; stop: StopInput & {
      id: string; state: string; orderId: string | null; actualAt: string | null;
    } }[];
    route: { lines: Point[][]; total: { distanceMeters: string; drivingSeconds: string };
      territory: "DomesticConfirmed" | "ForeignDetected" | "Unknown"; hasFerry: boolean | null;
      hasToll: boolean | null; warnings: string[] };
    capacity: { remainingKg: string; remainingM3: string }[];
  } | null;
};
export type TripListItem = { id: string; vehicleId: string; version: string; state: TripState;
  departure: string; latestEnd: string; origin: string; destination: string };

export class TripProblem extends Error {
  constructor(readonly status: number, readonly code?: string) {
    super(code ?? String(status));
  }
}

export function createTripApi(request: (path: string, init?: RequestInit) => Promise<Response>) {
  const base = "/api/v1/trips";
  const tripPath = (id: string) => `${base}/${encodeURIComponent(id)}`;
  const pending = new Map<string, string>();

  async function send<T>(path: string, init?: RequestInit): Promise<T> {
    const response = await request(path, init);
    if (!response.ok) {
      const problem = await response.json().catch(() => undefined);
      throw new TripProblem(response.status, problem?.code);
    }
    return response.json();
  }

  async function change(path: string, method: "POST" | "PATCH", input?: unknown, version?: string) {
    const body = input === undefined ? undefined : JSON.stringify(input);
    const signature = JSON.stringify([path, version, body]);
    const headers: Record<string, string> = {};
    if (body !== undefined) headers["Content-Type"] = "application/json";
    if (version) headers["If-Match"] = `"${version}"`;
    if (method === "POST") {
      const key = pending.get(signature) ?? crypto.randomUUID();
      pending.set(signature, key);
      headers["Idempotency-Key"] = key;
    }
    try {
      const result = await send<Trip>(path, { method, headers, body });
      pending.delete(signature);
      return result;
    } catch (error) {
      if (error instanceof TripProblem && error.status < 500) pending.delete(signature);
      throw error;
    }
  }

  return {
    matching: createMatchingApi(request),
    list: (cursor?: string) => send<{ items: TripListItem[]; nextCursor: string | null }>(
      cursor ? `${base}/mine?cursor=${encodeURIComponent(cursor)}` : `${base}/mine`),
    get: (id: string) => send<Trip>(tripPath(id)),
    create: (input: TripInput) => change(base, "POST", input),
    edit: (trip: Trip, input: TripInput) => change(tripPath(trip.id), "PATCH", input, trip.version),
    transition: (trip: Trip, action: "plan" | "activate" | "replan" | "finish" | "cancel", base?: OperationalBase) =>
      change(`${tripPath(trip.id)}/${action}`, "POST", action === "replan" ? { base: base ?? null } : undefined,
        trip.version),
    complete: (trip: Trip, stopId: string) =>
      change(`${tripPath(trip.id)}/stops/${encodeURIComponent(stopId)}/complete`, "POST", undefined, trip.version),
  };
}
export type TripApi = ReturnType<typeof createTripApi>;
