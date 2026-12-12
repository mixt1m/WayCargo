"use client";

import Link from "next/link";
import { readApiResponse } from "@/api/client";
import { useCursorPages } from "@/api/use-resource";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { formatDecimal } from "@/lib/format";
import { api } from "@/session/session";
import { TruckFigure } from "./truck-figure";
import { bodyVolume, formatSize, vehicleGaps, vehicleTitle, type Vehicle } from "./vehicle-model";

const loadPage = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/vehicles/mine", { params: { query: { cursor, limit: 12 } }, signal })).data!;

export function FleetList() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadPage);
  if (failure) return <Card><ErrorState title="Автомобили не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) {
    return <Card><EmptyState title="У вас пока нет автомобилей"><p>Добавьте машину, чтобы планировать рейсы.</p></EmptyState></Card>;
  }
  return <>
    <ul className="vehicle-grid" aria-label="Мои автомобили">{data.items.map(vehicle => <li key={vehicle.id}><VehicleCard vehicle={vehicle} /></li>)}</ul>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </>;
}

function VehicleCard({ vehicle }: { vehicle: Vehicle }) {
  return <Card className={`vehicle-card ${vehicle.active ? "" : "inactive"}`}>
    <div className="row-between">
      <h2><Link className="card-link" href={`/carrier/fleet/${vehicle.id}`}>{vehicleTitle(vehicle)}</Link></h2>
      <ReadyBadge vehicle={vehicle} />
    </div>
    <div className="vehicle-body">
      <dl>
        <div><dt>Полная масса</dt><dd>{formatDecimal(vehicle.maxGrossKg)} кг</dd></div>
        <div><dt>Грузовой отсек</dt><dd>{vehicle.interior ? formatSize(vehicle.interior) : "не указан"}</dd></div>
        {vehicle.interior && <div><dt>Объём</dt><dd>{bodyVolume(vehicle.interior)} м³</dd></div>}
      </dl>
      <TruckFigure />
    </div>
  </Card>;
}

export function ReadyBadge({ vehicle }: { vehicle: Vehicle }) {
  if (!vehicle.active) return <StatusBadge tone="neutral">Отключён</StatusBadge>;
  const { route, load } = vehicleGaps(vehicle);
  return route.length || load.length
    ? <StatusBadge tone="warning">Не хватает данных</StatusBadge> : <StatusBadge tone="success">Данные заполнены</StatusBadge>;
}
