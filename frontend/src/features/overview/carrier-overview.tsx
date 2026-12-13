"use client";

import Link from "next/link";
import { useCallback } from "react";
import { ClipboardList, Route, Send, Truck } from "lucide-react";
import { useResource } from "@/api/use-resource";
import { ProgressBar, StatusBadge, Table } from "@/components/ui/primitives";
import { loadMine } from "@/features/applications/application-api";
import { loadDocuments } from "@/features/documents/document-api";
import { currentDocument, type DocumentDetails } from "@/features/documents/document-model";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleTitle, type Vehicle } from "@/features/fleet/vehicle-model";
import { loadOrders } from "@/features/orders/order-api";
import { isOpen } from "@/features/orders/order-model";
import { loadOpenTrips, loadTrip } from "@/features/trips/trip-api";
import { tripLoad, tripStates, type TripListItem } from "@/features/trips/trip-model";
import { formatDecimal } from "@/lib/format";
import { useSession } from "@/session/use-session";
import { Events, Greeting, moscowTime, Orders, Panel, ROWS, Stat, Tasks, type Task } from "./widgets";

const loadCarrierOrders = async (signal: AbortSignal) => (await loadOrders("carrier", signal)).filter(isOpen);
const loadFleet = async (signal: AbortSignal) => (await loadVehicles(signal)).filter(item => item.active);

export function CarrierOverview() {
  const session = useSession();
  const trips = useResource(loadOpenTrips);
  const vehicles = useResource(loadFleet);
  const orders = useResource(loadCarrierOrders);
  const applications = useResource(loadMine);
  const documents = useResource(loadDocuments).data;
  const profile = session.status === "ready" ? session.profile : undefined;
  const active = trips.data?.filter(trip => trip.state === "Active").length ?? 0;

  return <>
    <Greeting />
    <Tasks items={carrierTasks(profile, vehicles.data, documents)} />
    <div className="stats-grid">
      <Stat source={trips} label="Рейсы" href="/carrier/trips" icon={<Route size={21} />} value={data => data.length}
        note={data => `В пути: ${active} · запланировано: ${data.length - active}`} />
      <Stat source={vehicles} label="Автомобили" href="/carrier/fleet" icon={<Truck size={21} />} tone="neutral" value={data => data.length}
        note={data => trips.data ? `В пути: ${data.filter(item => trips.data!.some(trip => trip.state === "Active" && trip.vehicleId === item.id)).length}` : "Работают"} />
      <Stat source={orders} label="Заказы в работе" href="/carrier/orders" icon={<ClipboardList size={21} />} tone="success" value={data => data.length}
        note={data => `Ждут погрузки: ${data.filter(item => item.order.state === "Confirmed").length}`} />
      <Stat source={applications} label="Отклики без ответа" href="/carrier/applications" icon={<Send size={20} />} tone="warning"
        value={data => data.filter(item => item.state === "Pending").length} note={data => `Всего откликов: ${data.length}`} />
    </div>
    <div className="dashboard-grid">
      <Panel source={trips} title="Ближайшие рейсы" href="/carrier/trips" linkLabel="Все рейсы" empty="Нет рейсов в пути и запланированных." isEmpty={data => !data.length}>
        {data => <Table label="Ближайшие рейсы">
          <thead><tr><th scope="col">Маршрут</th><th scope="col">Автомобиль</th><th scope="col">Выезд</th><th scope="col">Статус</th></tr></thead>
          <tbody>{inWork(data).map(trip => {
            const vehicle = vehicles.data?.find(item => item.id === trip.vehicleId);
            return <tr key={trip.id}>
              <th scope="row"><Link className="row-link" href={`/carrier/trips/${trip.id}`}>{trip.origin} — {trip.destination}</Link></th>
              <td>{vehicle ? vehicleTitle(vehicle) : "—"}</td>
              <td>{moscowTime(trip.departure)}</td>
              <td><StatusBadge tone={tripStates[trip.state].tone}>{tripStates[trip.state].label}</StatusBadge></td>
            </tr>;
          })}</tbody>
        </Table>}
      </Panel>
      <Panel source={trips} title="Загрузка машин" href="/carrier/matching?tab=trip" linkLabel="Подобрать грузы" empty="Появится, когда вы запланируете рейс." isEmpty={data => !data.length}>
        {data => <div className="load-list">{inWork(data).slice(0, 4).map(trip =>
          <TripLoad key={trip.id} trip={trip} vehicle={vehicles.data?.find(item => item.id === trip.vehicleId)} />)}</div>}
      </Panel>
      <Panel source={orders} title="Заказы в работе" href="/carrier/orders" linkLabel="Все заказы" empty="Заказ появится, когда отправитель примет ваш отклик." isEmpty={data => !data.length}>
        {data => <Orders items={data} workspace="carrier" />}
      </Panel>
      <Events workspace="carrier" />
    </div>
  </>;
}

// Moving trucks first, then the nearest departures.
const inWork = (trips: TripListItem[]) => trips.toSorted((a, b) => Number(b.state === "Active") - Number(a.state === "Active")).slice(0, ROWS);

function TripLoad({ trip: item, vehicle }: { trip: TripListItem; vehicle?: Vehicle }) {
  const { data, failure } = useResource(useCallback((signal: AbortSignal) => loadTrip(item.id, signal), [item.id]));
  const load = data && vehicle && tripLoad(data.trip, vehicle);
  return <div className="load-item">
    <span className="load-icon"><Truck size={18} aria-hidden /></span>
    <div>
      <div className="row-between"><strong>{item.origin} — {item.destination}</strong>{load && <strong>{load.percent}%</strong>}</div>
      {load ? <><ProgressBar label={`Загрузка: ${item.origin} — ${item.destination}`} value={load.percent} tone={load.percent >= 90 ? "warning" : "success"} />
        <small>Свободно {formatDecimal(load.freeKg)} кг{load.freeM3 && ` · ${formatDecimal(load.freeM3)} м³`}</small></>
        : <small>{data || failure ? "Загрузка неизвестна" : "Загрузка…"}</small>}
    </div>
  </div>;
}

// A carrier takes cargo only with an approved licence and papers of the truck, so what is missing comes first.
function carrierTasks(profile: { id: string; phone: string | null } | undefined, vehicles?: Vehicle[], documents?: DocumentDetails[]): Task[] {
  const tasks: Task[] = [];
  if (vehicles && !vehicles.length) tasks.push({ text: "Добавьте автомобиль, чтобы создавать рейсы", action: "Добавить", href: "/carrier/fleet/new" });
  const needed = (document?: DocumentDetails) => !document ? "не загружен" : document.state === "Rejected" ? "отклонён" : undefined;
  if (profile && documents) {
    const license = needed(currentDocument(documents, "DriverLicense", profile.id));
    if (license) tasks.push({ text: `Водительское удостоверение: файл ${license}`, action: "Загрузить", href: "/carrier/documents" });
    const papers = (vehicles ?? []).filter(item => needed(currentDocument(documents, "VehicleDocument", item.id)));
    if (papers.length) tasks.push({ text: `Нет документов на машины: ${papers.length}`, action: "Загрузить", href: "/carrier/documents" });
  }
  if (profile && !profile.phone) tasks.push({ text: "Укажите телефон для связи по заказу", action: "Добавить", href: "/carrier/profile" });
  return tasks;
}
