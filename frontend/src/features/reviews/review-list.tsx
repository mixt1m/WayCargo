"use client";

import { useCallback } from "react";
import { useCursorPages } from "@/api/use-resource";
import { Button, CursorPagination, Spinner } from "@/components/ui/primitives";
import { formatDecimal } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { loadReviews, loadShipperReviews } from "./review-api";
import { Stars } from "./stars";

const dayFormat = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", year: "numeric", timeZone: defaultTimeZone });

export function ReviewList({ driverId, cargoId }: { driverId: string; cargoId?: never } | { cargoId: string; driverId?: never }) {
  const { data, failure, reload, onPrevious, onNext } = useCursorPages(
    useCallback((cursor: string | undefined, signal: AbortSignal) => cargoId === undefined
      ? loadReviews(driverId, 10, cursor, signal)
      : loadShipperReviews(cargoId, 10, cursor, signal), [cargoId, driverId]));
  if (failure) return <p className="notice tone-danger" role="alert">Отзывы не загрузились. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>;
  if (!data) return <Spinner />;
  return <>
    {data.average === null ? <p className="muted">Отзывов пока нет.</p>
      : <p>Средняя оценка <strong>{formatDecimal(Number(data.average).toFixed(1))}</strong>, отзывов: {formatDecimal(data.count)}</p>}
    {data.items.length > 0 && <ul className="reviews">{data.items.map(({ id, rating, comment, createdAt }) => <li key={id}>
        <div className="row-between"><Stars rating={rating} /><small>{dayFormat.format(new Date(createdAt))}</small></div>
        {comment && <p className="description">{comment}</p>}
      </li>)}</ul>}
    {data.average !== null && data.items.length === 0 && <p className="muted">На этой странице отзывов больше нет.</p>}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </>;
}
