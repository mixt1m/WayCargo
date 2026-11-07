export type SizeMm = { lengthMm: number; widthMm: number; heightMm: number };
export type RearDoor = { leftMm: number; bottomMm: number; widthMm: number; heightMm: number };
export type Support = { xmm: number; tareReactionKg: string; maxReactionKg: string };
export type Temperature = { minCelsius: string; maxCelsius: string };

export type VehicleSpecification = {
  bodyKind: string;
  interior: SizeMm | null;
  door: RearDoor | null;
  maxPayloadKg: string;
  maxGrossKg: string;
  exterior: SizeMm | null;
  tareKg: string | null;
  supports: Support[];
  operatingRange: Temperature | null;
  tags: string[];
};

export type Vehicle = VehicleSpecification & {
  id: string;
  version: string;
  driverId: string;
  active: boolean;
};

type VehiclePage = { items: Vehicle[]; nextCursor: string | null };
type VehicleDetails = { vehicle: Vehicle; eligible: boolean };

export type FleetApi = {
  list(cursor?: string): Promise<VehiclePage>;
  get(id: string): Promise<VehicleDetails>;
  create(spec: VehicleSpecification, key: string): Promise<Vehicle>;
  revise(vehicle: Vehicle, spec: VehicleSpecification): Promise<Vehicle>;
  deactivate(vehicle: Vehicle, key: string): Promise<Vehicle>;
};

export class FleetProblem extends Error {
  constructor(readonly status: number, readonly code?: string,
    readonly errors?: Record<string, string[]>) {
    super(code ?? `HTTP ${status}`);
  }
}

// The shell supplies its authenticated request function and owns session renewal.
export function createFleetApi(request: (path: string, init?: RequestInit) => Promise<Response>): FleetApi {
  const base = "/api/v1/vehicles";
  const vehiclePath = (id: string) => `${base}/${encodeURIComponent(id)}`;

  async function send<T>(path: string, init?: RequestInit): Promise<T> {
    const response = await request(path, init);
    if (!response.ok) {
      const problem = await response.json().catch(() => undefined);
      throw new FleetProblem(response.status, problem?.code, problem?.errors);
    }

    return response.json();
  }

  return {
    list: cursor => send(cursor ? `${base}/mine?cursor=${encodeURIComponent(cursor)}` : `${base}/mine`),
    get: id => send(vehiclePath(id)),
    create: (spec, key) => send(base, {
      method: "POST",
      headers: { "Content-Type": "application/json", "Idempotency-Key": key },
      body: JSON.stringify(spec)
    }),
    revise: (vehicle, spec) => send(vehiclePath(vehicle.id), {
      method: "PATCH",
      headers: { "Content-Type": "application/json", "If-Match": `"${vehicle.version}"` },
      body: JSON.stringify(spec)
    }),
    deactivate: (vehicle, key) => send(`${vehiclePath(vehicle.id)}/deactivate`, {
      method: "POST",
      headers: { "Idempotency-Key": key, "If-Match": `"${vehicle.version}"` }
    })
  };
}
