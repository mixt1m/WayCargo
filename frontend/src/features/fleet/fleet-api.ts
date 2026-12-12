import { readApiResponse } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { api } from "@/session/session";
import type { Vehicle } from "./vehicle-model";

export type LoadedVehicle = { vehicle: Vehicle; eligible: boolean; etag: string };

export async function loadVehicle(id: string, signal?: AbortSignal): Promise<LoadedVehicle> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/vehicles/{id}", { params: { path: { id } }, signal }));
  return { ...data!, etag: etag! };
}

export const vehicleFailure = (error: unknown) => errorCode(error) === "StateConflict"
  ? "Автомобиль уже отключён или везёт подтверждённые грузы. Изменить его можно после завершения рейса." : errorMessage(error);

// One page of 100 is the API maximum and covers any real driver.
export const loadVehicles = async (signal?: AbortSignal): Promise<Vehicle[]> =>
  readApiResponse(await api.GET("/api/v1/vehicles/mine", { params: { query: { limit: 100 } }, signal })).data!.items;
