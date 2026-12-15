"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent, type ReactNode } from "react";
import { ArrowDown, ArrowUp, Coffee, MapPin, Trash2 } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { fieldErrors, isStale } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { AddressField } from "@/components/map/address-field";
import { Checkbox, FormField, Input } from "@/components/ui/fields";
import { Button, Card, EmptyState, ErrorState, IconButton, Spinner } from "@/components/ui/primitives";
import { loadVehicles } from "@/features/fleet/fleet-api";
import { vehicleGaps, type Vehicle } from "@/features/fleet/vehicle-model";
import { useFormErrors, type FormErrors } from "@/lib/use-form-errors";
import { api } from "@/session/session";
import { loadTrip, tripFailure, type LoadedTrip } from "./trip-api";
import { CostFields, PeriodFields, RestFields, TripDateField, VehicleField } from "./journey-fields";
import { SearchSettingsFields } from "./search-settings-fields";
import {
  editBody, emptyStop, emptyTrip, isChangeable, MAX_STOPS, stopKinds, toBody, toForm, tripFinishes, validateTrip,
  type StopForm, type TripFormValue,
} from "./trip-model";

export function TripEditor({ id }: { id?: string }) {
  const { data, failure, reload } = useResource(useCallback(async (signal: AbortSignal) => {
    const [vehicles, initial] = await Promise.all([loadVehicles(signal), id ? loadTrip(id, signal) : undefined]);
    return { vehicles: vehicles.filter(vehicle => vehicle.active), initial };
  }, [id]));
  if (failure) return <Card><ErrorState title="Данные для рейса не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  const { vehicles, initial } = data;
  if (initial && !isChangeable(initial.trip)) {
    return <Card><EmptyState title="Этот рейс уже нельзя изменить">
      <Link className="button secondary" href={`/carrier/trips/${id}`}>К рейсу</Link></EmptyState></Card>;
  }
  if (!initial && !vehicles.length) {
    return <Card><EmptyState title="Сначала добавьте автомобиль"><p>Маршрут рассчитывается по габаритам и массе машины.</p>
      <Link className="button primary" href="/carrier/fleet/new">Добавить автомобиль</Link></EmptyState></Card>;
  }
  return <TripForm key={initial?.etag} vehicles={vehicles} initial={initial} onReload={reload} />;
}

function TripForm({ vehicles, initial, onReload }: { vehicles: Vehicle[]; initial?: LoadedTrip; onReload: () => void }) {
  const router = useRouter();
  const commandKey = useCommandKey();
  const [baseline] = useState(() => initial ? toForm(initial.trip) : emptyTrip(vehicles.length === 1 ? vehicles[0].id : ""));
  const [openedAt] = useState(Date.now);
  const [form, setForm] = useState(baseline);
  const { formRef, errors, hasInvalid, check, reject } = useFormErrors(form, value => validateTrip(value, initial && baseline));
  const [stale, setStale] = useState(false);
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const id = initial?.trip.id;
  const { stops } = form;
  const last = stops.length - 1;
  const trip = initial?.trip;
  const active = trip?.state === "Active";
  const committed = !!trip?.commitments.length;
  const finishes = trip && tripFinishes(trip);
  const movedFinish = !!finishes?.moved;
  const fixedVisit = !!finishes && !trip?.primaryOrderId && (movedFinish || finishes.originalIndex >= 0);
  const fixedEnd = !!trip?.primaryOrderId || movedFinish;
  const cutoff = openedAt + Number(trip?.input.frozenHorizonSeconds ?? 0) * 1000;
  const fixedStops = new Set<string>();
  let restCutoff = cutoff;
  if (active) {
    fixedStops.add(trip.input.stops[0].id!);
    for (const item of trip.plan?.stops ?? []) {
      if (item.stop.state === "Pending" && Date.parse(item.arrival) > cutoff) break;
      fixedStops.add(item.stop.id);
      restCutoff = Math.max(restCutoff, Date.parse(item.departure));
    }
  }
  const fixedRests = new Set(active ? baseline.unavailable.filter((_, index) =>
    Date.parse(trip.input.unavailable[index].start) < restCutoff).map(item => item.key) : []);
  const locked = (stop: StopForm) => !!stop.id && fixedStops.has(stop.id);
  const change = (value: Partial<TripFormValue>) => setForm(current => ({ ...current, ...value }));
  const setStop = (key: string, value: Partial<StopForm>) =>
    setForm(current => ({ ...current, stops: current.stops.map(stop => stop.key === key ? { ...stop, ...value } : stop) }));
  const swap = (index: number) => change({ stops: stops.map((stop, position) =>
    position === index ? stops[index + 1] : position === index + 1 ? stops[index] : stop) });
  const vehicle = vehicles.find(item => item.id === form.vehicleId);
  const gaps = vehicle ? vehicleGaps(vehicle).route : [];

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setFailure(undefined);
    if (busy || stale || !check()) return;
    setBusy(true);
    try {
      const body = trip ? editBody(form, baseline, trip.input, fixedStops) : toBody(form);
      if (fixedVisit) body.stops[last] = trip!.input.stops.at(-1)!;
      const { data } = readApiResponse(id
        ? await api.PATCH("/api/v1/trips/{id}", {
          params: { path: { id }, header: { "If-Match": initial.etag } }, body,
        })
        : await api.POST("/api/v1/trips", { params: { header: commandHeaders(commandKey(body)) }, body }));
      router.push(`/carrier/trips/${data!.id}`);
    } catch (error) {
      setBusy(false);
      if (id && isStale(error)) {
        setStale(true);
        setFailure("Рейс уже изменился. Загрузите актуальные данные перед повторным редактированием.");
      } else {
        reject(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
        setFailure(tripFailure(error, { StateConflict: active
          ? "Изменение затрагивает выполненную или защищённую часть маршрута. Проверьте остановки и перерывы."
          : "Изменение недоступно при текущем состоянии рейса, автомобиля или заказов." }));
      }
    }
  }

  return <form ref={formRef} className="cargo-form" onSubmit={submit} noValidate>
    <Card className="panel form" role="group" aria-labelledby="vehicle-title">
      <h2 id="vehicle-title">Автомобиль</h2>
      <fieldset disabled={active || committed}>
        <VehicleField vehicles={vehicles} value={form.vehicleId} error={errors.vehicleId}
          onChange={vehicleId => change({ vehicleId })} />
      </fieldset>
      {(active || committed) && <p className="muted text-small">{active
        ? "После начала рейса автомобиль закреплён." : "Автомобиль закреплён в подтверждённых заказах."}</p>}
      {gaps.length > 0 && <p className="notice tone-warning">Рейс сохранится, но маршрут не построится. В <Link href={`/carrier/fleet/${form.vehicleId}/edit`}>данных машины</Link> нужно: {gaps.join(", ")}.</p>}
    </Card>
    {committed && <Card className="panel form">
      <h2>Остановки по заказам</h2>
      <p className="muted text-small">Адреса, очередность и временные окна погрузки и выгрузки закреплены в подтверждённых заказах.</p>
      <ul>{trip?.plan?.stops.filter(item => item.stop.orderId).map(({ stop }) =>
        <li key={stop.id}>{stopKinds[stop.kind]} · {stop.visit.place.displayAddress}</li>)}</ul>
    </Card>}
    {stops.map((stop, index) => <StopFields key={stop.key} path={`stops[${index}].visit`} value={stop} errors={errors}
      locked={locked(stop)} fixedPlace={index === last && (fixedEnd || fixedVisit)}
      fixedVisit={index === last && fixedVisit}
      number={index + 1} onChange={value => setStop(stop.key, value)}
      actions={index > 0 && index < last && <div className="header-actions">
        <IconButton label={`Поднять остановку ${index + 1}`} disabled={index === 1 || locked(stop) || locked(stops[index - 1])} onClick={() => swap(index - 1)}><ArrowUp size={16} aria-hidden /></IconButton>
        <IconButton label={`Опустить остановку ${index + 1}`} disabled={index === last - 1 || locked(stop) || locked(stops[index + 1])} onClick={() => swap(index)}><ArrowDown size={16} aria-hidden /></IconButton>
        <IconButton label={`Удалить остановку ${index + 1}`} disabled={locked(stop)} onClick={() => change({ stops: stops.filter(item => item.key !== stop.key) })}><Trash2 size={16} aria-hidden /></IconButton>
      </div>}>
      {index === 0 && <TripDateField name="departure" label="Выезд" zone={stop.timeZoneId}
        error={errors.departure} value={form.departure} onChange={departure => change({ departure })} />}
      {index === last && <TripDateField name="latestEnd" label="Закончить не позже" zone={stop.timeZoneId}
        error={errors.latestEnd} value={form.latestEnd} onChange={latestEnd => change({ latestEnd })} />}
      {index === last && movedFinish && <p className="notice tone-warning">
        Рейс завершится в точке «{finishes!.current.displayAddress}».
      </p>}
    </StopFields>)}
    <div className="form-actions">
      {([["Waypoint", "Добавить остановку", MapPin], ["Break", "Добавить отдых", Coffee]] as const).map(([kind, label, Icon]) =>
        <Button key={kind} variant="secondary" disabled={stops.length + (trip?.commitments.length ?? 0) * 2 >= MAX_STOPS || locked(stops[last])}
          onClick={() => change({ stops: [...stops.slice(0, -1), emptyStop(kind), stops[last]] })}><Icon size={16} aria-hidden />{label}</Button>)}
    </div>
    <RestFields zone={stops[0].timeZoneId} unavailable={form.unavailable} errors={errors} fixedRests={fixedRests}
      onChange={unavailable => change({ unavailable })} />
    <SearchSettingsFields value={form} errors={errors} onChange={change} />
    <Card className="panel form">
      <CostFields costs={form.costs} errors={errors} onChange={costs => change({ costs })} />
    </Card>
    {(failure || hasInvalid) && <p className="notice tone-danger" role="alert">{hasInvalid ? "Проверьте заполненные поля." : failure}</p>}
    <div className="form-actions">
      <Button type="submit" loading={busy} disabled={stale}>Сохранить</Button>
      {stale && <Button variant="secondary" onClick={onReload}>Загрузить актуальный рейс</Button>}
      <Link className="button secondary" href={id ? `/carrier/trips/${id}` : "/carrier/trips"}>Отмена</Link>
    </div>
  </form>;
}

function StopFields({ path, number, value, errors, actions, children, onChange, locked, fixedPlace, fixedVisit }: {
  path: string; number: number; value: StopForm; errors: FormErrors; actions: ReactNode; children: ReactNode;
  onChange: (change: Partial<StopForm>) => void; locked: boolean; fixedPlace: boolean; fixedVisit: boolean;
}) {
  const inner = value.kind !== "Start" && value.kind !== "End";
  return <Card className="panel form" role="group" aria-labelledby={`${path}-title`}>
    <div className="row-between"><h2 id={`${path}-title`}><span className="stop-number">{number}</span>
      {fixedVisit ? "Первоначальная конечная точка" : stopKinds[value.kind]}</h2>{actions}</div>
    {locked && <p className="muted text-small">{value.kind === "Start"
      ? "Место и время выезда закреплены после начала рейса." : "Остановка выполнена или находится в защитном интервале."}</p>}
    {fixedPlace && <p className="muted text-small">{fixedVisit
      ? "Адрес и временное окно обязательной остановки закреплены."
      : "Первоначальная конечная точка совпадает с местом выгрузки основного груза."}</p>}
    <fieldset className="form" disabled={locked}>
      <fieldset className="form" disabled={fixedPlace}>
        <AddressField path={path} value={value} error={errors[`${path}.place.displayAddress`]} onChange={onChange} />
      </fieldset>
      {children}
      {inner && <FormField id={`${path}.serviceSeconds`} label={value.kind === "Break" ? "Сколько отдыхаете, мин" : "Сколько стоите, мин"} error={errors[`${path}.serviceSeconds`]}>
        {props => <Input {...props} className="short" inputMode="numeric" value={value.serviceMinutes} onChange={event => onChange({ serviceMinutes: event.target.value })} />}
      </FormField>}
      {(inner || value.windowed) && <fieldset className="form" disabled={fixedVisit}>
        <Checkbox label="Нужно быть здесь в определённое время" checked={value.windowed} onChange={event => onChange({ windowed: event.target.checked })} />
        {value.windowed && <PeriodFields path={`${path}.window`} labels={["Не раньше", "Уехать не позже"]} value={value} error={errors[`${path}.window`]} onChange={onChange} />}
      </fieldset>}
    </fieldset>
  </Card>;
}
