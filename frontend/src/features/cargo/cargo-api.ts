import { HttpError, readApiResponse } from "@/api/client";
import { api } from "@/session/session";
import type { CargoDetails } from "./cargo-model";

export type LoadedCargo = { cargo: CargoDetails; etag: string };

export async function loadCargo(id: string, signal?: AbortSignal): Promise<LoadedCargo> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/cargo/{id}", { params: { path: { id } }, signal }));
  // A carrier gets a public card of someone else's cargo from the same address; it does not belong to this workspace.
  if (!data || !("state" in data)) throw new HttpError(404, { code: "NotFound" } as HttpError["problem"]);
  return { cargo: data as CargoDetails, etag: etag! };
}
