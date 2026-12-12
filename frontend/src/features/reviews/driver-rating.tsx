"use client";

import { useCallback } from "react";
import { Star } from "lucide-react";
import { useResource } from "@/api/use-resource";
import { Dialog } from "@/components/ui/interactive";
import { formatDecimal } from "@/lib/format";
import { loadReviews } from "./review-api";
import { ReviewList } from "./review-list";

// The API does not show the name of a carrier before the order, only the reviews are public.
export function DriverRating({ driverId }: { driverId: string }) {
  const { data, failure } = useResource(useCallback((signal: AbortSignal) => loadReviews(driverId, 1, undefined, signal), [driverId]));
  if (failure) return <span className="muted">Рейтинг не загрузился</span>;
  if (!data) return <span className="muted">…</span>;
  if (!data.average) return <>Новый перевозчик<small>отзывов пока нет</small></>;
  return <><span className="rating"><Star size={16} aria-label="Рейтинг" />{formatDecimal(Number(data.average).toFixed(1))}</span>
    <Dialog trigger={<button type="button" className="link-button">отзывов: {formatDecimal(data.count)}</button>} title="Отзывы о перевозчике" description="Отзывы отправителей после завершённых заказов.">
      <ReviewList driverId={driverId} />
    </Dialog></>;
}
