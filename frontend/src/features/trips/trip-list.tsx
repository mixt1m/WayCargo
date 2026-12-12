"use client";

import Link from "next/link";
import { useCallback } from "react";
import { readApiResponse } from "@/api/client";
import { useCursorPages, useResource } from "@/api/use-resource";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleTitle } from "@/features/fleet/vehicle-model";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { api } from "@/session/session";
import { tripStates } from "./trip-model";

const loadPage = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/trips/mine", { params: { query: { cursor, limit: 12 } }, signal })).data!;

// List items carry no time zone, so the whole list uses Moscow time and says so.
const time = (value: string) => `${formatDateTime(value, defaultTimeZone)} МСК`;

export function TripList() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadPage);
  const vehicles = useResource(useCallback((signal: AbortSignal) => loadVehicles(signal), [])).data;
  if (failure) return <Card><ErrorState title="Рейсы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) {
    return <Card><EmptyState title="У вас пока нет рейсов"><p>Создайте рейс, чтобы построить маршрут и подбирать попутные грузы.</p></EmptyState></Card>;
  }
  return <>
    <ul className="vehicle-grid" aria-label="Мои рейсы">{data.items.map(trip => {
      const { label, tone } = tripStates[trip.state];
      const vehicle = vehicles?.find(item => item.id === trip.vehicleId);
      return <li key={trip.id}><Card className={`vehicle-card ${trip.state === "Cancelled" ? "inactive" : ""}`}>
        <div className="row-between">
          <h2><Link className="card-link" href={`/carrier/trips/${trip.id}`}>Рейс {formatDateTime(trip.departure, defaultTimeZone)}</Link></h2>
          <StatusBadge tone={tone}>{label}</StatusBadge>
        </div>
        {vehicle && <p className="muted text-small">{vehicleTitle(vehicle)}</p>}
        <ol className="timeline trip-route">
          <li><strong>{trip.origin}</strong><small>Выезд {time(trip.departure)}</small></li>
          <li><strong>{trip.destination}</strong><small>Закончить до {time(trip.latestEnd)}</small></li>
        </ol>
      </Card></li>;
    })}</ul>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </>;
}
