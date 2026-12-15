import { commandHeaders, readApiResponse, type CursorPage } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { isStale } from "@/api/errors";
import { api } from "@/session/session";
import type { CargoCard, Job, RecommendationDetail } from "./matching-model";

const PAGE_SIZE = 10;

export async function loadJob(id: string, signal?: AbortSignal): Promise<{ job: Job; etag: string }> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/matching-jobs/{id}", { params: { path: { id } }, signal }));
  return { job: data!, etag: etag! };
}

export const loadRecommendations = async (id: string, cursor?: string, signal?: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/matching-jobs/{id}/recommendations", {
    params: { path: { id }, query: { cursor, limit: PAGE_SIZE } }, signal,
  })).data!;

export async function loadRecommendation(id: string, recommendationId: string, signal: AbortSignal): Promise<RecommendationDetail | null> {
  const result = await api.GET("/api/v1/matching-jobs/{id}/recommendations/{recommendationId}", {
    params: { path: { id, recommendationId } }, signal,
  });
  return result.response.status === 404 ? null : readApiResponse(result).data!;
}

export const startJob = async (tripId: string, key: string): Promise<Job> =>
  readApiResponse(await api.POST("/api/v1/trips/{id}/matching-jobs", { params: { path: { id: tripId }, header: commandHeaders(key) } })).data!;

export async function calculateManual(id: string, cargoId: string, key: string, signal: AbortSignal): Promise<string> {
  const { data } = readApiResponse(await api.POST("/api/v1/trips/{id}/manual-recommendations/{cargoId}", {
    params: { path: { id, cargoId }, header: commandHeaders(key) }, signal,
  }));
  return data!.id;
}

export const loadManualRecommendation = async (id: string, signal: AbortSignal): Promise<RecommendationDetail> =>
  readApiResponse(await api.GET("/api/v1/manual-recommendations/{id}", { params: { path: { id } }, signal })).data!;

export type PrimaryCargoRequest = components["schemas"]["PrimaryCargoRequest"];
export type PrimaryCargoReceipt = components["schemas"]["PrimaryCargoReceipt"];
export type PrimaryCargoCalculation = components["schemas"]["PrimaryCargoCalculation"];

export const calculatePrimary = async (body: PrimaryCargoRequest, key: string, signal: AbortSignal) =>
  readApiResponse(await api.POST("/api/v1/primary-cargo-calculations", {
    params: { header: commandHeaders(key) }, body, signal,
  })).data!;

export const loadPrimary = async (id: string, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/primary-cargo-calculations/{id}", {
    params: { path: { id } }, signal,
  })).data!;

// The version grows with every checked cargo, so a running job needs a fresh one and a few attempts.
export async function changeJob(id: string, action: "continue" | "cancel", commandKey: (payload: unknown) => string): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    const { etag } = await loadJob(id);
    const params = { path: { id }, header: { ...commandHeaders(commandKey({ id, action, etag })), "If-Match": etag } };
    try {
      readApiResponse(action === "cancel"
        ? await api.POST("/api/v1/matching-jobs/{id}/cancel", { params })
        : await api.POST("/api/v1/matching-jobs/{id}/continue", { params }));
      return;
    } catch (error) {
      if (!isStale(error) || attempt === 5) throw error;
    }
  }
}

// Only what a carrier's card shares with the full details, which the API returns for own cargo.
type CargoBrief = Pick<CargoCard, "title" | "totalMassKg" | "totalVolumeM3"> & Record<"pickup" | "delivery", { locality: string }>
  & Record<"pickupZone" | "deliveryZone", string>;
export async function loadCargo(id: string, signal: AbortSignal): Promise<CargoBrief> {
  const cargo = readApiResponse(await api.GET("/api/v1/cargo/{id}", { params: { path: { id } }, signal })).data!;
  const zone = (visit: typeof cargo.pickup) => "place" in visit ? visit.place.timeZoneId : visit.timeZoneId;
  return { ...cargo, pickupZone: zone(cargo.pickup), deliveryZone: zone(cargo.delivery) };
}

export const loadPublished = async (cursor: string | undefined, signal: AbortSignal): Promise<CursorPage<CargoCard>> =>
  readApiResponse(await api.GET("/api/v1/cargo/published", { params: { query: { cursor, limit: 20 } }, signal })).data!;

export const loadPublishedDetails = async (id: string, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/cargo/{id}/published-details", { params: { path: { id } }, signal })).data!;

export type PublishedDetails = Awaited<ReturnType<typeof loadPublishedDetails>>;
