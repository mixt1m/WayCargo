"use client";

import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { useState } from "react";
import { ArrowRight } from "lucide-react";
import { useCursorPages, useResource } from "@/api/use-resource";
import { FormField, Select } from "@/components/ui/fields";
import { Dialog, Tabs } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, Table } from "@/components/ui/primitives";
import { loadOpenTrips } from "@/features/trips/trip-api";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { loadPublished } from "./matching-api";
import { ManualTripSearch } from "./manual-trip-search";
import { PrimaryCargoSearch } from "./primary-cargo-search";
import { PublishedCargoDetails } from "./published-cargo-details";
import { TripSearch } from "./trip-search";

export function MatchingView() {
  const params = useSearchParams();
  const tab = params.get("tab") ?? (params.has("trip") || params.has("job") ? "trip" : "all");
  return <Tabs label="Какие грузы показать" value={tab === "trip" ? "trip" : "all"}
    onValueChange={value => {
      const next = new URLSearchParams(params);
      next.set("tab", value);
      window.history.pushState(null, "", `?${next}`);
    }} items={[
    { value: "all", label: "Все грузы", content: <PublishedCargo /> },
    { value: "trip", label: "Подобрать к рейсу", content: <TripMatching /> },
  ]} />;
}

// The API does not list the searches of a trip, so the address keeps the current one across reloads.
const remember = (trip: string, job?: string) =>
  window.history.replaceState(null, "", `?${new URLSearchParams(job ? { trip, job } : { trip }).toString()}`);

function TripMatching() {
  const params = useSearchParams();
  const { data: trips, failure, reload } = useResource(loadOpenTrips);
  if (failure) return <Card><ErrorState title="Рейсы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!trips) return <Card className="panel"><Spinner /></Card>;
  if (!trips.length) {
    return <Card><EmptyState title="Нет рейса с маршрутом"><p>Грузы подбираются к запланированному рейсу или к рейсу в пути. Создайте рейс и постройте маршрут.</p>
      <Link className="button primary" href="/carrier/trips">К рейсам</Link></EmptyState></Card>;
  }
  const chosen = trips.find(item => item.id === params.get("trip"));
  const trip = chosen ?? trips[0];
  return <TripSearch key={trip.id} tripId={trip.id} jobId={chosen && (params.get("job") ?? undefined)} onStart={job => remember(trip.id, job)}>
    <FormField id="trip" label="Рейс">
      {props => <Select {...props} value={trip.id} onChange={event => remember(event.target.value)}>
        {trips.map(item => <option key={item.id} value={item.id}>
          {`${formatDateTime(item.departure, defaultTimeZone)} МСК · ${item.origin} — ${item.destination}`}</option>)}
      </Select>}
    </FormField>
  </TripSearch>;
}

function PublishedCargo() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadPublished);
  if (failure) return <Card><ErrorState title="Грузы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) return <Card><EmptyState title="Опубликованных грузов пока нет" /></Card>;
  return <Card className="panel">
    <Table label="Опубликованные грузы">
      <thead><tr><th scope="col">Груз</th><th scope="col">Погрузка</th><th scope="col">Выгрузка</th><th scope="col">Места</th><th scope="col">Цена</th><th scope="col">Действия</th></tr></thead>
      <tbody>{data.items.map(cargo => <tr key={cargo.id}>
        <th scope="row"><strong>{cargo.title}</strong>
          <small>{cargo.pickup.locality} <ArrowRight size={12} aria-label="—" /> {cargo.delivery.locality}</small></th>
        <td>{formatWindow(cargo.pickup.window, cargo.pickup.timeZoneId)}</td>
        <td>{formatWindow(cargo.delivery.window, cargo.delivery.timeZoneId)}</td>
        <td>{cargo.pieceCount} шт.<small>{formatDecimal(cargo.totalMassKg)} кг · {formatDecimal(cargo.totalVolumeM3)} м³</small></td>
        <td className="no-wrap"><strong>{formatRubles(cargo.price)}</strong></td>
        <td><Dialog wide title="Подробности груза" description="Адреса, время и условия перевозки"
          trigger={<Button variant="secondary" aria-label={`Подробнее о грузе «${cargo.title}»`}>Подробнее</Button>}>
          <CatalogDetails id={cargo.id} />
        </Dialog></td>
      </tr>)}</tbody>
    </Table>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </Card>;
}

function CatalogDetails({ id }: { id: string }) {
  const [selection, setSelection] = useState<
    { kind: "manual" } | { kind: "primary"; deliveryZone: string }>();
  const back = () => setSelection(undefined);
  if (selection?.kind === "manual") return <ManualTripSearch cargoId={id} onBack={back} />;
  if (selection?.kind === "primary") return <PrimaryCargoSearch cargoId={id} deliveryZone={selection.deliveryZone} onBack={back} />;
  return <PublishedCargoDetails id={id} onManual={() => setSelection({ kind: "manual" })}
    onPrimary={deliveryZone => setSelection({ kind: "primary", deliveryZone })} />;
}
