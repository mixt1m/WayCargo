import { commandHeaders, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { api } from "@/session/session";

type Schemas = components["schemas"];
export type OwnReview = Schemas["OwnReview"];
export type Review = Schemas["PublicReview"];
export const MAX_COMMENT = 2000;

export const loadReviews = async (driverId: string, limit: number, cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/drivers/{id}/reviews", { params: { path: { id: driverId }, query: { limit, cursor } }, signal })).data!;

export const loadShipperReviews = async (cargoId: string, limit: number, cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/cargo/{id}/published-details/reviews", { params: { path: { id: cargoId }, query: { limit, cursor } }, signal })).data!;

// No answer body means that the order has no review yet.
export const loadOwnReview = async (orderId: string, signal?: AbortSignal): Promise<{ review?: OwnReview }> =>
  ({ review: readApiResponse(await api.GET("/api/v1/orders/{id}/review", { params: { path: { id: orderId } }, signal })).data || undefined });

export async function createReview(orderId: string, rating: number, comment: string | null, key: string): Promise<void> {
  readApiResponse(await api.POST("/api/v1/orders/{id}/review", { params: { path: { id: orderId }, header: commandHeaders(key) }, body: { rating, comment } }));
}
