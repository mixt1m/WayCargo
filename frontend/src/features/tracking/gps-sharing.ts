import { HttpError, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import type { Point } from "@/lib/place";
import { api, sessionStore } from "@/session/session";

type Sample = components["schemas"]["GpsSample"];

const INTERVAL_MS = 10_000;
const MAX_BATCH = 100;
const MAX_QUEUE = 300;

// "paused" keeps collecting points while the server or the network does not answer.
export type Sharing = {
  tripId: string;
  status: "waiting" | "sending" | "paused" | "stopped";
  problem?: string;
  location?: Point;
  sentAt?: string;
};

// Lives outside the pages: a driver opens an order to mark the loading and keeps sharing the position.
let state: Sharing | undefined;
let session: AbortController | undefined;
const listeners = new Set<() => void>();

export const sharingStore = {
  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
  get: () => state,
  getServer: () => undefined,
};

function publish(next: Sharing | undefined) {
  state = next;
  listeners.forEach(listener => listener());
}

export function stopSharing(tripId?: string) {
  if (!state || tripId !== undefined && state.tripId !== tripId) return;
  session?.abort();
  publish(undefined);
}

const refusals: Record<number, string> = {
  403: "Передавать местоположение может только перевозчик с подтверждённой почтой.",
  404: "Рейс не найден. Передача остановлена.",
  409: "Рейс уже не в пути. Передача остановлена.",
  422: "Сервер не принял координаты. Проверьте дату и время на устройстве.",
};

export function startSharing(tripId: string) {
  session?.abort();
  const controller = session = new AbortController();
  const { signal } = controller;
  const owner = sessionStore.get().profile?.id;
  const queue: Sample[] = [];
  let sending = false;
  let resumeAt = 0;
  publish({ tripId, status: "waiting" });

  const update = (change: Partial<Sharing>) => { if (!signal.aborted) publish({ ...state!, problem: undefined, ...change }); };
  const refuse = (problem: string) => {
    if (signal.aborted) return;
    controller.abort();
    publish({ tripId, status: "stopped", problem });
  };
  if (!window.isSecureContext || !navigator.geolocation) {
    refuse("Браузер не даёт определить местоположение. Откройте сайт по HTTPS.");
    return;
  }

  async function flush() {
    if (sending || !queue.length || signal.aborted || Date.now() < resumeAt) return;
    sending = true;
    const batch = queue.splice(0, MAX_BATCH);
    try {
      // The points keep their ids, so a batch that did arrive before a lost answer is not stored twice.
      readApiResponse(await api.POST("/api/v1/trips/{tripId}/gps/batches", {
        params: { path: { tripId } }, body: { samples: batch }, signal: AbortSignal.any([signal, AbortSignal.timeout(15_000)]),
      }));
      update({ status: "sending", sentAt: new Date().toISOString() });
    } catch (error) {
      if (signal.aborted) return;
      const refusal = error instanceof HttpError ? refusals[error.status] : undefined;
      if (refusal) return refuse(refusal);
      queue.unshift(...batch);
      if (error instanceof HttpError) resumeAt = Date.now() + Number(error.retryAfter || 0) * 1000;
      update({ status: "paused", problem: "Нет связи с сервером. Точки сохранены и уйдут, когда связь вернётся." });
    } finally {
      sending = false;
    }
  }

  // A new reading each time, not a watch: a watch stays silent while the truck stands, and its position would look outdated.
  let reading = false;
  const read = () => {
    if (reading || signal.aborted) return;
    reading = true;
    navigator.geolocation.getCurrentPosition(({ coords, timestamp }) => {
      reading = false;
      if (signal.aborted) return;
      const { latitude, longitude, accuracy, speed, heading } = coords;
      queue.push({
        clientSampleId: crypto.randomUUID(), recordedAt: new Date(timestamp).toISOString(), latitude, longitude, accuracyMeters: accuracy,
        speedMetersPerSecond: speed !== null && speed >= 0 ? speed : null,
        headingDegrees: heading !== null && heading >= 0 && heading < 360 ? heading : null,
      });
      queue.splice(0, queue.length - MAX_QUEUE);
      update({ location: { latitude, longitude }, problem: state?.problem });
      void flush();
    }, error => {
      reading = false;
      if (signal.aborted) return;
      if (error.code === error.PERMISSION_DENIED) {
        return refuse("Браузер не разрешил определять местоположение. Разрешите доступ в настройках сайта и включите передачу снова.");
      }
      update({ status: "waiting", problem: "Не удалось определить местоположение. Пробуем снова." });
      void flush();
    }, { enableHighAccuracy: true, maximumAge: 0, timeout: INTERVAL_MS });
  };

  const timer = setInterval(read, INTERVAL_MS);
  // Nobody else may go on sharing after a sign-out, and another account cannot write to this trip.
  const unsubscribe = sessionStore.subscribe(() => {
    const { status, profile } = sessionStore.get();
    if (status === "anonymous" || profile && profile.id !== owner) stopSharing();
  });
  signal.addEventListener("abort", () => {
    queue.length = 0;
    if (session === controller) session = undefined;
    clearInterval(timer);
    unsubscribe();
  });
  read();
}
