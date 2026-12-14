"use client";

import Link from "next/link";
import { useCallback, useEffect, useMemo, useState } from "react";
import { ArrowLeft, LocateFixed, PackageSearch, Pencil } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorCode, errorMessage, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { RouteMap } from "@/components/map/route-map";
import { ConfirmDialog } from "@/components/ui/interactive";
import { Button, Card, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { loadVehicle, type LoadedVehicle } from "@/features/fleet/fleet-api";
import { loadTone, TruckFigure } from "@/features/fleet/truck-figure";
import { vehicleGaps, vehicleTitle } from "@/features/fleet/vehicle-model";
import { stopSharing } from "@/features/tracking/gps-sharing";
import { TripSharing, useSharing } from "@/features/tracking/trip-sharing";
import { formatDateTime, formatDecimal, formatDuration, formatKilometres, formatWindow } from "@/lib/format";
import type { Point } from "@/lib/place";
import { timeZoneLabel } from "@/lib/time-zones";
import { StopScheduleDetails, TripCostDetails, TripTimeDetails } from "@/components/ui/trip-calculation";
import { api } from "@/session/session";
import { loadTrip, tripFailure, type LoadedTrip } from "./trip-api";
import { completedStops, DEFAULT_SEARCH_RADIUS_KM, isChangeable, nextStop, originalFinishLabel, stopKinds, tripFinishes, tripLoad, tripStates, type Trip } from "./trip-model";

type Transition = "plan" | "activate" | "replan" | "finish" | "finish-early" | "cancel";
type Position = { location: Point; at: string };
type Command = { action: Transition; base?: Position } | { stopId: string };

const conflicts: Partial<Record<Transition | "complete", string>> = {
  plan: "Маршрут не построен: машина занята другим рейсом в это время или отключена.",
  activate: "Рейс не начать: срок вышел, машина занята другим рейсом или её данные изменились. Если изменились данные, пересчитайте маршрут.",
  complete: "Остановку пока нельзя отметить. Проверьте, наступило ли время выезда.",
};

export function TripView({ id }: { id: string }) {
  const { data, failure, reload, replace } = useResource(useCallback((signal: AbortSignal) => loadTrip(id, signal), [id]));
  const back = <Link className="back-link" href="/carrier/trips"><ArrowLeft size={16} aria-hidden />Мои рейсы</Link>;
  if (failure) return <>{back}<Card><ErrorState title="Рейс не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card></>;
  if (!data) return <>{back}<Card className="panel"><Spinner /></Card></>;
  return <>{back}<TripPage loaded={data} onChange={replace} /></>;
}

function TripPage({ loaded, onChange }: { loaded: LoadedTrip; onChange: (loaded: LoadedTrip) => void }) {
  const { trip, etag } = loaded;
  const { id, state, input, plan } = trip;
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  const [departureBlocked, setDepartureBlocked] = useState(false);
  const [locating, setLocating] = useState(false);
  const [position, setPosition] = useState<Position>();
  const searchRadiusKm = input.searchRadiusKm ?? DEFAULT_SEARCH_RADIUS_KM;
  const vehicle = useResource(useCallback((signal: AbortSignal) => loadVehicle(input.vehicleId, signal), [input.vehicleId])).data;
  const stops = useMemo(() => (plan?.stops.map(({ stop }) => stop) ?? input.stops).map(stop => stop.visit.place.location), [plan, input]);
  const next = nextStop(trip);
  const finishes = tripFinishes(trip);
  const sharing = useSharing();
  const pickingPosition = state === "Active" && locating;
  useEffect(() => {
    if (state === "Completed" || state === "Cancelled") stopSharing(id);
  }, [id, state]);

  async function run(command: Command) {
    setBusy(true);
    setFailure(undefined);
    setDepartureBlocked(false);
    const header = { ...commandHeaders(commandKey({ command, etag })), "If-Match": etag };
    try {
      const response = readApiResponse("stopId" in command
        ? await api.POST("/api/v1/trips/{id}/stops/{stopId}/complete", { params: { path: { id, stopId: command.stopId }, header } })
        : command.action === "replan"
          ? await api.POST("/api/v1/trips/{id}/replan", { params: { path: { id }, header }, body: { base: command.base ?? null } })
          : await api.POST(`/api/v1/trips/{id}/${command.action}`, { params: { path: { id }, header } }));
      onChange({ trip: response.data!, etag: response.etag! });
      setLocating(false);
      setPosition(undefined);
      if (response.data!.state === "Completed") stopSharing(id);
    } catch (error) {
      if (isStale(error)) {
        try {
          const updated = await loadTrip(id);
          onChange(updated);
          setFailure("Рейс изменили в другом окне. Показаны новые данные, проверьте их и повторите.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        setDepartureBlocked(errorCode(error) === "TripDepartureNotReached");
        const conflict = conflicts["stopId" in command ? "complete" : command.action];
        setFailure(tripFailure(error, { ...(conflict && { StateConflict: conflict }),
          ...("base" in command && command.base && { InvalidInput: "Место принимается только после времени выезда и до конца рейса." }) }));
      }
    }
    setBusy(false);
  }

  // The server accepts only a position newer than the last confirmed one and never from the future.
  function place(location: Point) {
    // Server times have microseconds, which Date cuts off, hence the extra millisecond.
    const since = Date.parse(trip.base?.at ?? input.departure) + 1;
    setFailure(undefined);
    setPosition({ location, at: new Date(Math.max(since, Date.now() - 5000)).toISOString() });
  }
  const locate = () => navigator.geolocation.getCurrentPosition(
    ({ coords }) => place({ latitude: coords.latitude, longitude: coords.longitude }),
    () => setFailure("Не удалось определить местоположение. Отметьте его на карте."), { timeout: 10_000, enableHighAccuracy: true });

  const start = input.stops[0].visit.place;
  const { label, tone } = tripStates[state];
  return <>
    <PageHeader title={`Рейс ${formatDateTime(input.departure, start.timeZoneId)}`}><div className="header-actions">
      {(state === "Draft" || state === "Planned") && !trip.commitments.length &&
        <ConfirmDialog closeOnConfirm trigger={<Button variant="secondary" disabled={busy}>Отменить рейс</Button>} title="Отменить рейс?"
          description="Вернуть отменённый рейс нельзя." confirmLabel="Отменить рейс" cancelLabel="Не отменять" onConfirm={() => void run({ action: "cancel" })} />
      }
      {isChangeable(trip) && <Link className="button secondary" href={`/carrier/trips/${id}/edit`}><Pencil size={16} aria-hidden />Изменить</Link>}
      {state === "Draft" && <Button loading={busy} onClick={() => void run({ action: "plan" })}>Построить маршрут</Button>}
      {state === "Planned" && <>
        <Button variant="secondary" disabled={busy} onClick={() => void run({ action: "replan" })}>Пересчитать</Button>
        <ConfirmDialog closeOnConfirm trigger={<Button loading={busy}>Начать рейс</Button>} title="Начать рейс?"
          description="После старта отмечайте пройденные остановки. Настройки подбора и расходы можно менять в пути."
          confirmLabel="Начать" onConfirm={() => void run({ action: "activate" })} />
      </>}
      {state === "Active" && next && <Button variant="secondary" disabled={busy || locating} onClick={() => setLocating(true)}><LocateFixed size={16} aria-hidden />Я в другом месте</Button>}
      {state === "Active" && next && !next.stop.orderId && <ConfirmDialog closeOnConfirm trigger={<Button loading={busy}>Отметить остановку</Button>}
        title={`${stopKinds[next.stop.kind]}: готово?`} description={`${next.stop.visit.place.displayAddress}. Отметку нельзя снять.`}
        confirmLabel="Готово" onConfirm={() => void run({ stopId: next.stop.id })} />}
      {state === "Active" && !next && <Button loading={busy} onClick={() => void run({ action: "finish" })}>Завершить рейс</Button>}
      {state === "Active" && <ConfirmDialog closeOnConfirm
        trigger={<Button variant="secondary" disabled={busy}>Досрочно завершить рейс</Button>} title="Досрочно завершить рейс?"
        description="Автомобиль и перевозчик освободятся для другого рейса. Передача GPS и подбор грузов остановятся, ожидающие отклики закроются. Маршрут и отметки останутся в истории."
        confirmLabel="Досрочно завершить" onConfirm={() => void run({ action: "finish-early" })} />}
    </div></PageHeader>
    {failure && <p className="notice tone-danger page-notice" role="alert">{failure}
      {departureBlocked && <> <Link href={`/carrier/trips/${id}/edit`}>Изменить время выезда</Link>.</>}
    </p>}
    {(state === "Draft" || state === "Planned") && vehicle && <Readiness loaded={vehicle} />}
    <div className="cargo-layout">
      <div className="stack">
        {state === "Active" && <TripSharing tripId={id} hasOrders={trip.commitments.length > 0} />}
        <Card className="panel">
          {pickingPosition && <div className="locating" role="group" aria-label="Текущее место">
            <p>{position ? "Место отмечено." : "Нажмите на карте, где вы сейчас."}</p>
            <Button variant="secondary" onClick={locate}>Определить автоматически</Button>
            <Button disabled={!position} loading={busy} onClick={() => void run({ action: "replan", base: position })}>Пересчитать отсюда</Button>
            <Button variant="ghost" onClick={() => { setLocating(false); setPosition(undefined); }}>Отмена</Button>
          </div>}
          <RouteMap label="Карта рейса" stops={stops} lines={plan?.route.lines} completed={completedStops(trip)}
            namedStop={finishes.originalIndex >= 0 ? { index: finishes.originalIndex, label: originalFinishLabel } : undefined}
            pin={state === "Active" ? position?.location ?? trip.base?.location : undefined}
            truck={state === "Active" && sharing?.tripId === id ? sharing.location : undefined}
            truckStale={sharing?.status === "paused"} onPick={pickingPosition ? place : undefined} />
          {!plan && <p className="muted text-small map-note">Линия маршрута и время прибытия появятся после расчёта.</p>}
        </Card>
        <Card className="panel"><h2>Остановки</h2><Stops trip={trip} /></Card>
      </div>
      <Card className="panel summary">
        <StatusBadge tone={tone}>{label}</StatusBadge>
        {trip.finishedEarly && <p>Завершён досрочно</p>}
        {vehicle && <Load trip={trip} loaded={vehicle} />}
        <dl className="details">
          {vehicle && <div><dt>Автомобиль</dt><dd><Link href={`/carrier/fleet/${input.vehicleId}`}>{vehicleTitle(vehicle.vehicle)}</Link></dd></div>}
          {finishes.moved && <>
            <div><dt>Первоначальная конечная точка</dt><dd>{finishes.original.displayAddress}</dd></div>
            <div><dt>Текущая конечная точка</dt><dd>{finishes.current.displayAddress}</dd></div>
          </>}
          <div><dt>Закончить до</dt><dd>{formatDateTime(input.latestEnd,
            (plan?.stops.at(-1)?.stop ?? input.stops.at(-1)!).visit.place.timeZoneId)}</dd></div>
          {trip.completedAt && <div><dt>Фактическое окончание</dt><dd>{formatDateTime(trip.completedAt, start.timeZoneId)}</dd></div>}
          <div><dt>Крюк ради груза</dt><dd>до {formatKilometres(input.maxExtraMeters)}, {formatDuration(input.maxExtraSeconds)}</dd></div>
          <div><dt>Радиус поиска</dt><dd>{searchRadiusKm} км</dd></div>
          <div><dt>Режим завершения</dt><dd>{input.finishMode === "Flexible"
            ? `После последней выгрузки, до ${input.maxFinishDistanceKm ?? 50} км от исходной точки`
            : "В указанной точке"}</dd></div>
        </dl>
        {plan && <>
          <h2>{plan.metrics?.isRemaining ? "План от точки пересчёта" : "План рейса"}</h2>
          {plan.metrics?.isRemaining && <p className="muted text-small">{formatDateTime(plan.metrics.from, start.timeZoneId)}</p>}
          <dl className="details"><div><dt>Расстояние</dt>
            <dd>{formatKilometres(plan.metrics?.distanceMeters ?? plan.route.total.distanceMeters)}</dd></div></dl>
          <TripTimeDetails time={plan.metrics?.time} driving={plan.route.total.drivingSeconds} />
          {trip.plannedCosts ? <TripCostDetails costs={trip.plannedCosts.knownTotal}
            missing={trip.plannedCosts.missingCosts} details={trip.plannedCosts} />
            : <p className="muted text-small">Подробный расчёт расходов отсутствует.</p>}
        </>}
        {plan && <RouteNotes route={plan.route} />}
        {(state === "Planned" || state === "Active" && next) && <Link className="button primary matching-link" href={`/carrier/matching?trip=${id}`}><PackageSearch size={16} aria-hidden />Подобрать грузы</Link>}
      </Card>
    </div>
  </>;
}

function Readiness({ loaded: { vehicle, eligible } }: { loaded: LoadedVehicle }) {
  const { route } = vehicleGaps(vehicle);
  if (vehicle.active && eligible && !route.length) return null;
  return <div className="notice tone-warning page-notice" role="note">
    {!vehicle.active && <p>Автомобиль отключён. Выберите в рейсе другой.</p>}
    {vehicle.active && route.length > 0 && <p>Маршрут для этой машины не построится. Нужно: {route.join(", ")}.</p>}
    {vehicle.active && !eligible && <p>Маршрут построится после допуска: администратор должен одобрить водительское удостоверение и документ на машину. <Link href="/carrier/documents">Открыть документы</Link></p>}
  </div>;
}

function Load({ trip, loaded: { vehicle } }: { trip: Trip; loaded: LoadedVehicle }) {
  const load = tripLoad(trip, vehicle);
  return <>
    <TruckFigure load={load?.percent} />
    {load && <div className="truck-percent">
      <strong className={load.percent ? `tone-${loadTone(load.percent)}` : undefined}>{load.percent}%</strong>
      <p>{load.percent ? trip.state === "Active" ? "занято сейчас" : "занято на самом полном участке" : "машина пустая"}</p>
      <p>Свободно {formatDecimal(load.freeKg)} кг{load.freeM3 && `, ${formatDecimal(Number(load.freeM3).toFixed(1))} м³`}</p>
    </div>}
  </>;
}

function Stops({ trip: { id, plan, input, state } }: { trip: Trip }) {
  if (!plan) {
    return <ol className="timeline">{input.stops.map(({ id, kind, visit }) => <li key={id}>
      <small>{stopKinds[kind]}{stay(visit.serviceSeconds)}</small><strong>{visit.place.displayAddress}</strong>
      <p>{formatWindow(visit.window, visit.place.timeZoneId)} <span className="muted">· {timeZoneLabel(visit.place.timeZoneId)}</span></p>
    </li>)}</ol>;
  }
  const next = state === "Active" ? plan.stops.findIndex(({ stop }) => stop.state !== "Completed") : -1;
  return <ol className="timeline">{plan.stops.map(({ stop, arrival, departure, timing }, index) => {
    const zone = stop.visit.place.timeZoneId;
    const leg = plan.capacity.at(index);
    return <li key={stop.id} className={stop.state === "Completed" ? "done" : undefined} aria-current={index === next ? "step" : undefined}>
      <small>{stop.id === id && stop.kind === "Waypoint" ? originalFinishLabel : stopKinds[stop.kind]}{stay(stop.visit.serviceSeconds)}</small><strong>{stop.visit.place.displayAddress}</strong>
      <StopScheduleDetails kind={stop.kind} arrival={arrival} departure={departure} timing={timing}
        zone={zone} actualAt={stop.actualAt} state={stop.state} />
      {state === "Completed" && <p className="text-small">
        {stop.state === "Completed" ? "Выполнена" : stop.state === "Arrived" ? "Прибытие отмечено" : "Не посещена"}
      </p>}
      {leg && <p className="muted text-small">Дальше свободно {formatDecimal(leg.remainingKg)} кг</p>}
      {stop.orderId && <p className="text-small">{index === next && "Эта остановка отмечается в заказе, когда груз погружен или выгружен. "}
        <Link href={`/carrier/orders/${stop.orderId}`}>Открыть заказ</Link></p>}
    </li>;
  })}</ol>;
}

const stay = (seconds: string) => Number(seconds) > 0 ? ` · ${formatDuration(seconds)}` : "";

function RouteNotes({ route }: { route: NonNullable<Trip["plan"]>["route"] }) {
  const notes = [
    route.territory === "ForeignDetected" && "Маршрут заходит в другую страну.",
    route.territory === "Unknown" && "Не подтверждено, что маршрут целиком идёт по России.",
    route.hasFerry && "На маршруте есть паром.",
    route.hasToll && "Есть платные участки.",
    route.warnings.includes("TruckLengthAndWidthNotVerified") && "Ограничения по длине и ширине машины сервис маршрутов не проверял.",
  ].filter(Boolean);
  return notes.length > 0 && <ul className="route-notes">{notes.map(note => <li key={String(note)}>{note}</li>)}</ul>;
}
