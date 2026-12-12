"use client";

import { useCallback } from "react";
import { Star } from "lucide-react";
import { useResource } from "@/api/use-resource";
import { formatDecimal } from "@/lib/format";
import { loadRating } from "./application-api";

// The API does not show the name of a carrier, only the rating is public.
export function DriverRating({ driverId }: { driverId: string }) {
  const { data, failure } = useResource(useCallback((signal: AbortSignal) => loadRating(driverId, signal), [driverId]));
  if (failure) return <span className="muted">Рейтинг не загрузился</span>;
  if (!data) return <span className="muted">…</span>;
  if (!data.average) return <>Новый перевозчик<small>отзывов пока нет</small></>;
  return <><span className="rating"><Star size={16} aria-label="Рейтинг" />{formatDecimal(Number(data.average).toFixed(1))}</span><small>отзывов: {formatDecimal(data.count)}</small></>;
}
