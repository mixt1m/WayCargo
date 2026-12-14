"use client";

import Link from "next/link";
import { memo, useCallback, useEffect, useMemo, useState } from "react";
import { HttpError } from "@/api/client";
import { errorCode } from "@/api/errors";
import { useResource } from "@/api/use-resource";
import { RouteMap } from "@/components/map/route-map";
import { Button, Card, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { StopScheduleDetails, TripCostDetails, TripTimeDetails } from "@/components/ui/trip-calculation";
import { ApplyCard } from "@/features/applications/apply-card";
import { stopKinds } from "@/features/trips/trip-model";
import { formatDateTime, formatDecimal, formatKilometres } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";
import { loadPrimary, type PrimaryCargoCalculation, type PrimaryCargoReceipt } from "./matching-api";
import { primaryReasons, warningList } from "./matching-model";

export function PrimaryCargoResult({ receipt, vehicle, onRecalculate, onApplied }: {
  receipt: PrimaryCargoReceipt; vehicle: string; onRecalculate: () => void; onApplied: () => void;
}) {
  const [unavailable, setUnavailable] = useState(() => Date.parse(receipt.validUntil) <= Date.now() ? "Expired" : undefined);
  const { data, failure, reload } = useResource(useCallback(async (signal: AbortSignal) => {
    if (unavailable) return;
    try {
      return await loadPrimary(receipt.id, signal);
    } catch (error) {
      if (error instanceof HttpError && [401, 403, 404, 409, 410].includes(error.status)) {
        if (!signal.aborted) setUnavailable(errorCode(error) ?? "NotFound");
        return;
      }
      throw error;
    }
  }, [receipt.id, unavailable]), 15_000);
  useEffect(() => {
    const expires = () => setUnavailable("Expired");
    const timer = setTimeout(expires, Math.max(0, Date.parse(receipt.validUntil) - Date.now()));
    return () => clearTimeout(timer);
  }, [receipt.validUntil]);

  if (unavailable) {
    const code = unavailable;
    return <EmptyState title="Расчёт недоступен">
      <p>{code === "StateConflict" ? "Условия изменились или по грузу уже есть отклик без ответа."
        : primaryReasons[code] ?? primaryReasons.StaleVersion}</p>
      <div className="form-actions"><Button onClick={onRecalculate}>Новый расчёт</Button>
        {code === "StateConflict" && <Link className="button secondary" href="/carrier/applications">Мои отклики</Link>}</div>
    </EmptyState>;
  }
  if (failure) return <ErrorState title="Расчёт не загрузился">
    <p>{failure}</p><Button onClick={reload}>Повторить</Button>
  </ErrorState>;
  if (!data) return <Spinner label="Загружаем результат расчёта…" />;
  const { terms, proposedRoute } = data;
  const pickup = proposedRoute.stops.find(({ stop }) => stop.kind === "Pickup")!;
  const delivery = proposedRoute.stops.find(({ stop }) => stop.kind === "Delivery")!;
  const time = (value: string, zone: string) => `${formatDateTime(value, zone)} (${timeZoneLabel(zone)})`;
  const pickupLabel = pickup.timing ? "Погрузка" : "Прибытие на погрузку";
  return <div className="stack">
    <PrimaryRoute data={data} />
    <PrimaryEconomics data={data} />
    <ApplyCard input={{ primaryCalculationId: data.id }} price={terms.price} onApplied={onApplied} onOutdated={setUnavailable}
      primary={{ vehicle, errors: primaryReasons,
        schedule: `${pickupLabel} ${time(pickup.timing?.serviceStart ?? pickup.arrival, pickup.stop.visit.place.timeZoneId)}, выгрузка до ${time(delivery.timing?.serviceEnd ?? delivery.departure, delivery.stop.visit.place.timeZoneId)}`,
      }} />
    <div><Button variant="secondary" onClick={onRecalculate}>Изменить параметры расчёта</Button></div>
  </div>;
}

const PrimaryRoute = memo(function PrimaryRoute({ data }: { data: PrimaryCargoCalculation }) {
  const { proposedRoute: { route, stops, metrics } } = data;
  const visits = useMemo(() => stops.filter(({ stop }) => stop.kind !== "End"), [stops]);
  const markers = useMemo(() => visits.map(({ stop }) => stop.visit.place.location), [visits]);
  const emptyLeg = Number(route.legs[0]?.distanceMeters) > 0;
  const notes = warningList(data.warnings);
  return <Card className="panel stack">
    <h3>Маршрут перевозки</h3>
    <RouteMap label="Карта перевозки основного груза" stops={markers} lines={route.lines} emptyLeg={emptyLeg} />
    <ul className="legend" aria-label="Обозначения на карте">
      {emptyLeg && <li><span className="legend-empty-leg" />Порожний участок до погрузки · {formatKilometres(route.legs[0].distanceMeters)}</li>}
      <li><span className="legend-baseline" />Маршрут с грузом</li>
      {visits.map(({ stop }, index) => <li key={stop.id}><span className="legend-stop" aria-hidden>{index + 1}</span>{stopKinds[stop.kind]}</li>)}
    </ul>
    <dl className="details">
      <div><dt>Пробег</dt><dd>{formatKilometres(route.total.distanceMeters)}</dd></div>
    </dl>
    <TripTimeDetails time={metrics?.time} total={data.totalSeconds} driving={route.total.drivingSeconds} />
    {notes.length > 0 && <ul className="route-notes">{notes.map(note => <li key={note}>{note}</li>)}</ul>}
    <h3>Расписание перевозки</h3>
    <ol className="timeline">{stops.map(({ stop, arrival, departure, timing }) => {
      const { displayAddress, timeZoneId } = stop.visit.place;
      return <li key={stop.id}>
        <small>{stopKinds[stop.kind]}</small>
        <strong>{displayAddress}</strong>
        <StopScheduleDetails kind={stop.kind} arrival={arrival} departure={departure} zone={timeZoneId} timing={timing} />
      </li>;
    })}</ol>
  </Card>;
}, (previous, next) => previous.data.id === next.data.id);

function PrimaryEconomics({ data }: { data: PrimaryCargoCalculation }) {
  const { economics, terms, proposedRoute } = data;
  const remaining = proposedRoute.capacity.length ? {
    kg: Math.min(...proposedRoute.capacity.map(leg => Number(leg.remainingKg))),
    m3: Math.min(...proposedRoute.capacity.map(leg => Number(leg.remainingM3))),
  } : undefined;
  return <Card className="panel stack">
    <h3>Стоимость и вместимость</h3>
    <TripCostDetails costs={economics.knownCosts} missing={economics.missingCosts} details={economics.details}
      price={terms.price} profit={economics.profit} afterKnown={economics.afterKnownCosts} />
    <dl className="details">
      <div><dt>Проверка укладки</dt><dd>Груз помещается, размещение проверено</dd></div>
      {remaining && <div><dt>Минимальный остаток вместимости</dt>
        <dd>{formatDecimal(String(remaining.kg))} кг · {formatDecimal(remaining.m3.toFixed(2))} м³</dd></div>}
      <div><dt>Расчёт действует до</dt>
        <dd>{formatDateTime(data.validUntil, data.request.origin.timeZoneId)} · {timeZoneLabel(data.request.origin.timeZoneId)}</dd></div>
    </dl>
  </Card>;
}
