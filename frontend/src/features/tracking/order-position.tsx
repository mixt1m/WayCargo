"use client";

import { useEffect, useMemo, useState } from "react";
import { HttpError, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { RouteMap } from "@/components/map/route-map";
import { Card, StatusBadge } from "@/components/ui/primitives";
import { formatClock, formatDateTime, formatKilometres } from "@/lib/format";
import type { Point } from "@/lib/place";
import { defaultTimeZone } from "@/lib/time-zones";
import { api } from "@/session/session";

type Latest = components["schemas"]["LatestPosition"];
type Answer = { latest: Latest } | { hidden: true } | { failed: true };

const POLL_MS = 5_000;
const ROUGH_METERS = 200;

async function loadLatest(orderId: string, signal: AbortSignal): Promise<Answer> {
  try {
    return { latest: readApiResponse(await api.GET("/api/v1/orders/{orderId}/tracking/latest", { params: { path: { orderId } }, signal })).data! };
  } catch (error) {
    // Any refusal removes the last point from the page: the right to see it may be over.
    return error instanceof HttpError && error.status === 404 ? { hidden: true } : { failed: true };
  }
}

function usePosition(orderId: string) {
  const [answer, setAnswer] = useState<Answer>();
  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    let timer: ReturnType<typeof setTimeout>;
    let busy = false;
    const poll = async () => {
      if (busy || document.hidden) return;
      busy = true;
      clearTimeout(timer);
      const next = await loadLatest(orderId, AbortSignal.any([signal, AbortSignal.timeout(15_000)]));
      busy = false;
      if (signal.aborted) return;
      setAnswer(next);
      timer = setTimeout(() => void poll(), POLL_MS);
    };
    void poll();
    document.addEventListener("visibilitychange", poll, { signal });
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [orderId]);
  return answer;
}

export function OrderPosition({ orderId, confirmed, pickup, delivery }: { orderId: string; confirmed: boolean; pickup: Point; delivery: Point }) {
  const answer = usePosition(orderId);
  const stops = useMemo(() => [pickup, delivery], [pickup, delivery]);
  const latest = answer && "latest" in answer ? answer.latest : undefined;
  const position = latest?.position;
  return <Card className="panel">
    <div className="position-title"><h2>Где машина</h2>
      {position && <StatusBadge tone={latest.isStale ? "warning" : "success"}>{latest.isStale ? "Давно не на связи" : "На связи"}</StatusBadge>}</div>
    <RouteMap label="Машина на карте" stops={stops} truck={position?.location} truckStale={latest?.isStale} />
    <p className="text-small map-note">{position ? <PositionNote position={position} stale={latest.isStale} />
      : !answer ? "Узнаём, где машина…"
      : "failed" in answer ? "Связь прервалась, пробуем снова."
      : "latest" in answer ? "Перевозчик в пути, но пока не передаёт местоположение."
      : confirmed ? "Машина появится на карте, когда перевозчик начнёт рейс." : "Местоположение машины сейчас недоступно."}</p>
  </Card>;
}

function PositionNote({ position: { recordedAt, speedMetersPerSecond: speed, accuracyMeters }, stale }: { position: NonNullable<Latest["position"]>; stale: boolean }) {
  return <>{[
    stale ? `Последняя точка: ${formatDateTime(recordedAt, defaultTimeZone)} МСК` : `Обновлено в ${formatClock(recordedAt)}`,
    !stale && speed !== null && `${Math.round(speed * 3.6)} км/ч`,
    accuracyMeters >= ROUGH_METERS && `место примерное, точность ${formatKilometres(String(accuracyMeters))}`,
  ].filter(Boolean).join(" · ")}</>;
}
