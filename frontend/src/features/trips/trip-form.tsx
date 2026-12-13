"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState, type FormEvent, type ReactNode } from "react";
import { ArrowDown, ArrowUp, Coffee, MapPin, Trash2 } from "lucide-react";
import { commandHeaders, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors, isStale } from "@/api/errors";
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
import { SearchRadiusField } from "./search-radius-field";
import {
  emptyStop, emptyTrip, isChangeable, MAX_STOPS, stopKinds, toBody, toForm, validateTrip,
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
  return <TripForm vehicles={vehicles} initial={initial} />;
}

function TripForm({ vehicles, initial }: { vehicles: Vehicle[]; initial?: LoadedTrip }) {
  const router = useRouter();
  const commandKey = useCommandKey();
  const [form, setForm] = useState(() => initial ? toForm(initial.trip) : emptyTrip(vehicles.length === 1 ? vehicles[0].id : ""));
  const { formRef, errors, hasInvalid, check, reject } = useFormErrors(form, validateTrip);
  const [etag, setEtag] = useState(initial?.etag);
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const id = initial?.trip.id;
  const { stops } = form;
  const last = stops.length - 1;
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
    if (!check()) return;
    setBusy(true);
    try {
      const body = toBody(form);
      const original = initial && toBody(toForm(initial.trip));
      const { searchRadiusKm, ...otherFields } = body;
      const radiusChanged = searchRadiusKm !== original?.searchRadiusKm;
      const { data } = readApiResponse(id
        ? original && radiusChanged &&
          JSON.stringify({ ...body, searchRadiusKm: original.searchRadiusKm }) === JSON.stringify(original)
          ? await api.PATCH("/api/v1/trips/{id}/search-radius", {
            params: { path: { id }, header: { "If-Match": etag! } }, body: { searchRadiusKm: Number(searchRadiusKm) },
          })
          : await api.PATCH("/api/v1/trips/{id}", {
            params: { path: { id }, header: { "If-Match": etag! } }, body: radiusChanged ? body : otherFields,
          })
        : await api.POST("/api/v1/trips", { params: { header: commandHeaders(commandKey(body)) }, body }));
      router.push(`/carrier/trips/${data!.id}`);
    } catch (error) {
      setBusy(false);
      if (id && isStale(error)) {
        try {
          setEtag((await loadTrip(id)).etag);
          setFailure("Рейс изменили в другом окне. Проверьте значения и сохраните ещё раз, чтобы заменить их.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        reject(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
        setFailure(tripFailure(error, { StateConflict: "Автомобиль отключён или рейс уже начат. Проверьте их состояние." }));
      }
    }
  }

  return <form ref={formRef} className="cargo-form" onSubmit={submit} noValidate>
    <Card className="panel form" role="group" aria-labelledby="vehicle-title">
      <h2 id="vehicle-title">Автомобиль</h2>
      <VehicleField vehicles={vehicles} value={form.vehicleId} error={errors.vehicleId}
        onChange={vehicleId => change({ vehicleId })} />
      {gaps.length > 0 && <p className="notice tone-warning">Рейс сохранится, но маршрут не построится. В <Link href={`/carrier/fleet/${form.vehicleId}/edit`}>данных машины</Link> нужно: {gaps.join(", ")}.</p>}
    </Card>
    {stops.map((stop, index) => <StopFields key={stop.key} path={`stops[${index}].visit`} value={stop} errors={errors}
      number={index + 1} onChange={value => setStop(stop.key, value)}
      actions={index > 0 && index < last && <div className="header-actions">
        <IconButton label={`Поднять остановку ${index + 1}`} disabled={index === 1} onClick={() => swap(index - 1)}><ArrowUp size={16} aria-hidden /></IconButton>
        <IconButton label={`Опустить остановку ${index + 1}`} disabled={index === last - 1} onClick={() => swap(index)}><ArrowDown size={16} aria-hidden /></IconButton>
        <IconButton label={`Удалить остановку ${index + 1}`} onClick={() => change({ stops: stops.filter(item => item.key !== stop.key) })}><Trash2 size={16} aria-hidden /></IconButton>
      </div>}>
      {index === 0 && <TripDateField name="departure" label="Выезд" zone={stop.timeZoneId}
        error={errors.departure} value={form.departure} onChange={departure => change({ departure })} />}
      {index === last && <TripDateField name="latestEnd" label="Закончить не позже" zone={stop.timeZoneId}
        error={errors.latestEnd} value={form.latestEnd} onChange={latestEnd => change({ latestEnd })} />}
    </StopFields>)}
    <div className="form-actions">
      {([["Waypoint", "Добавить остановку", MapPin], ["Break", "Добавить отдых", Coffee]] as const).map(([kind, label, Icon]) =>
        <Button key={kind} variant="secondary" disabled={stops.length >= MAX_STOPS}
          onClick={() => change({ stops: [...stops.slice(0, -1), emptyStop(kind), stops[last]] })}><Icon size={16} aria-hidden />{label}</Button>)}
    </div>
    <RestFields zone={stops[0].timeZoneId} unavailable={form.unavailable} errors={errors}
      onChange={unavailable => change({ unavailable })} />
    <Card className="panel form" role="group" aria-labelledby="matching-title">
      <div><h2 id="matching-title">Попутные грузы</h2><p className="muted text-small">Насколько можно отклониться от маршрута ради груза</p></div>
      <SearchRadiusField value={form.searchRadiusKm} error={errors.searchRadiusKm}
        onChange={searchRadiusKm => change({ searchRadiusKm })} />
      <div className="form-row">
        {([["maxExtraMeters", "extraKm", "Крюк до, км"], ["maxExtraSeconds", "extraMinutes", "Лишнее время до, мин"], ["frozenHorizonSeconds", "frozenMinutes", "Не менять ближайшие, мин"]] as const).map(([path, name, label]) =>
          <FormField key={path} id={path} label={label} error={errors[path]}>
            {props => <Input {...props} inputMode="decimal" value={form[name]} onChange={event => change({ [name]: event.target.value })} />}
          </FormField>)}
      </div>
      <CostFields costs={form.costs} errors={errors} onChange={costs => change({ costs })} />
    </Card>
    {(failure || hasInvalid) && <p className="notice tone-danger" role="alert">{hasInvalid ? "Проверьте заполненные поля." : failure}</p>}
    <div className="form-actions">
      <Button type="submit" loading={busy}>Сохранить</Button>
      <Link className="button secondary" href={id ? `/carrier/trips/${id}` : "/carrier/trips"}>Отмена</Link>
    </div>
  </form>;
}

function StopFields({ path, number, value, errors, actions, children, onChange }: {
  path: string; number: number; value: StopForm; errors: FormErrors; actions: ReactNode; children: ReactNode;
  onChange: (change: Partial<StopForm>) => void;
}) {
  const inner = value.kind !== "Start" && value.kind !== "End";
  return <Card className="panel form" role="group" aria-labelledby={`${path}-title`}>
    <div className="row-between"><h2 id={`${path}-title`}><span className="stop-number">{number}</span>{stopKinds[value.kind]}</h2>{actions}</div>
    <AddressField path={path} value={value} error={errors[`${path}.place.displayAddress`]} onChange={onChange} />
    {children}
    {inner && <FormField id={`${path}.serviceSeconds`} label={value.kind === "Break" ? "Сколько отдыхаете, мин" : "Сколько стоите, мин"} error={errors[`${path}.serviceSeconds`]}>
      {props => <Input {...props} className="short" inputMode="numeric" value={value.serviceMinutes} onChange={event => onChange({ serviceMinutes: event.target.value })} />}
    </FormField>}
    {(inner || value.windowed) && <Checkbox label="Нужно быть здесь в определённое время" checked={value.windowed} onChange={event => onChange({ windowed: event.target.checked })} />}
    {value.windowed && <PeriodFields path={`${path}.window`} labels={["Не раньше", "Уехать не позже"]} value={value} error={errors[`${path}.window`]} onChange={onChange} />}
  </Card>;
}
