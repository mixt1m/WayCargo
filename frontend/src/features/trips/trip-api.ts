import { readAllPages, readApiResponse } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { api } from "@/session/session";
import type { Trip, TripListItem } from "./trip-model";

export type LoadedTrip = { trip: Trip; etag: string };

export async function loadTrip(id: string, signal?: AbortSignal): Promise<LoadedTrip> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/trips/{id}", { params: { path: { id } }, signal }));
  return { trip: data!, etag: etag! };
}

const messages: Record<string, string> = {
  TripDepartureNotReached: "Запланированное время выезда ещё не наступило.",
  TripCargoOnboard: "Рейс нельзя завершить досрочно, пока в кузове есть груз.",
  TripOrdersOutstanding: "Рейс нельзя завершить досрочно, пока есть невыполненные заказы.",
  Forbidden: "Нет допуска. Нужны одобренные администратором водительское удостоверение и документ на эту машину.",
  InvalidInput: "Сервер не принял данные рейса. Проверьте адреса, даты и длительности.",
  NoRoute: "Маршрут не укладывается в заданное время. Сдвиньте срок, окна остановок или отдых.",
  UnsupportedProfile: "Для этой машины маршрут не строится. Проверьте её габариты и полную массу.",
  StaleVersion: "Машину изменили во время расчёта. Повторите.",
  StateConflict: "Сейчас это действие недоступно. Обновите страницу и проверьте рейс.",
  QuotaExceeded: "Лимит расчёта маршрутов на сегодня исчерпан. Повторите позже.",
  InvalidProviderResponse: "Сервис маршрутов ответил с ошибкой. Повторите позже.",
  ProviderUnavailable: "Сервис маршрутов недоступен. Повторите позже.",
  ProvenInfeasible: "Подтверждённые грузы не помещаются в эту машину.",
};

export const tripFailure = (error: unknown, overrides: Record<string, string> = {}) => {
  const code = errorCode(error) ?? "";
  return overrides[code] ?? messages[code] ?? errorMessage(error);
};

// Trips that can take cargo. The API has no filter by state and returns the oldest first, so every page is read.
export async function loadOpenTrips(signal: AbortSignal): Promise<TripListItem[]> {
  const trips = await readAllPages(async cursor =>
    readApiResponse(await api.GET("/api/v1/trips/mine", { params: { query: { cursor, limit: 100 } }, signal })).data!);
  return trips.filter(trip => trip.state === "Planned" || trip.state === "Active").sort((a, b) => a.departure.localeCompare(b.departure));
}
