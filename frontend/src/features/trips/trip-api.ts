import { readApiResponse } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { api } from "@/session/session";
import type { Trip } from "./trip-model";

export type LoadedTrip = { trip: Trip; etag: string };

export async function loadTrip(id: string, signal?: AbortSignal): Promise<LoadedTrip> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/trips/{id}", { params: { path: { id } }, signal }));
  return { trip: data!, etag: etag! };
}

const messages: Record<string, string> = {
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
