"use client";

import { useCallback } from "react";
import { useCursorPages } from "@/api/use-resource";
import { Button, CursorPagination, Spinner } from "@/components/ui/primitives";
import { formatDecimal } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { loadReviews } from "./review-api";
import { Stars } from "./stars";

const dayFormat = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", year: "numeric", timeZone: defaultTimeZone });

// Reviews are public and name neither the shipper nor the order.
export function ReviewList({ driverId }: { driverId: string }) {
  const { data, failure, reload, onPrevious, onNext } = useCursorPages(
    useCallback((cursor: string | undefined, signal: AbortSignal) => loadReviews(driverId, 10, cursor, signal), [driverId]));
  if (failure) return <p className="notice tone-danger" role="alert">Отзывы не загрузились. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>;
  if (!data) return <Spinner />;
  if (!data.average) return <p className="muted">Отзывов пока нет.</p>;
  return <>
    <p>Средняя оценка <strong>{formatDecimal(Number(data.average).toFixed(1))}</strong>, отзывов: {formatDecimal(data.count)}</p>
    <ul className="reviews">{data.items.map(({ id, rating, comment, createdAt }) => <li key={id}>
      <div className="row-between"><Stars rating={rating} /><small>{dayFormat.format(new Date(createdAt))}</small></div>
      {comment && <p className="description">{comment}</p>}
    </li>)}</ul>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </>;
}
